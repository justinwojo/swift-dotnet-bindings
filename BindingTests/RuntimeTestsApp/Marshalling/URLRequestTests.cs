// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Foundation;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Exercises the URLRequest ObjC bridge through scalar, optional, property and array routes.
/// </summary>
public class URLRequestTests : TestBase
{
    public URLRequestTests(TestResults results) : base(results) { }

    public void TestScalarRequestRoundTrip()
    {
        const string address = "https://example.com/path";
        using var helper = new URLRequestTestHelper();
        var request = helper.CreateRequest(NSUrl.FromString(address)!);
        AssertNotNull(request, "CreateRequest with a path returns a request");

        var url = helper.GetRequestURL(request);
        AssertNotNull(url, "GetRequestURL returns Some for a request created with a URL");
        AssertEqual(address, url!.AbsoluteString, "GetRequestURL preserves the original path");
        AssertTrue(helper.GetTimeout(request) > 0, "GetTimeout for the created request returns a positive default");
    }

    public void TestAcceptOptionalRequest()
    {
        using var helper = new URLRequestTestHelper();
        var request = helper.CreateRequest(NSUrl.FromString("https://example.com")!);
        AssertTrue(helper.AcceptOptionalRequest(request), "AcceptOptionalRequest Some returns true");
        AssertFalse(helper.AcceptOptionalRequest(null), "AcceptOptionalRequest None returns false");
    }

    public void TestGetOptionalRequest()
    {
        const string address = "https://example.com/optional";
        using var helper = new URLRequestTestHelper();
        var request = helper.GetOptionalRequest(NSUrl.FromString(address)!);
        AssertNotNull(request, "GetOptionalRequest with a URL returns Some");
        AssertEqual(address, request!.Url?.AbsoluteString, "GetOptionalRequest Some preserves the URL");
    }

    public void TestStoredRequestPropertyRoundTrip()
    {
        using var helper = new URLRequestTestHelper();
        var initial = helper.StoredRequest;
        AssertNotNull(initial, "StoredRequest getter returns the initial request");
        AssertEqual("https://default.com", initial!.Url?.AbsoluteString, "StoredRequest getter preserves the default URL");

        const string address = "https://setter-test.com";
        helper.StoredRequest = helper.CreateRequest(NSUrl.FromString(address)!);
        var updated = helper.StoredRequest;
        AssertNotNull(updated, "StoredRequest returns a request after assignment");
        AssertEqual(address, updated!.Url?.AbsoluteString, "StoredRequest returns the assigned URL");
    }

    public void TestRequestArrayBridging()
    {
        using var helper = new URLRequestTestHelper();
        var requests = helper.GetRequestArray();
        AssertNotNull(requests, "GetRequestArray returns a non-null collection");
        AssertEqual(2, requests!.Count, "GetRequestArray returns two requests");
        AssertEqual("https://a.com", requests[0]!.Url?.AbsoluteString, "GetRequestArray preserves the first request URL");
        AssertEqual("https://b.com", requests[1]!.Url?.AbsoluteString, "GetRequestArray preserves the second request URL");

        var first = helper.CreateRequest(NSUrl.FromString("https://one.com")!);
        var second = helper.CreateRequest(NSUrl.FromString("https://two.com")!);
        AssertEqual(2, helper.AcceptRequestArray(new[] { first, second }), "AcceptRequestArray receives both managed-supplied requests");
    }
}
