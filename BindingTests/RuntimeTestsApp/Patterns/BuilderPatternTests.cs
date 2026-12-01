// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Patterns;

public class BuilderPatternTests : TestBase
{
    public BuilderPatternTests(TestResults results) : base(results) { }

    public void TestRequestBuilderDefaultTimeout()
    {
        using var builder = new RequestBuilder("https://example.com/api");
        AssertEqual("https://example.com/api", builder.Url, "Constructor URL");
        AssertEqual("GET", builder.Method, "Default method");
        AssertEqual(30, builder.Timeout, "Default timeout");
        AssertEqual(0, builder.RetryCount, "Default retry count");
    }

    public void TestRequestBuilderUrlSetter()
    {
        using var builder = new RequestBuilder("https://example.com");
        builder.Url = "https://updated.com";
        AssertEqual("https://updated.com", builder.Url, "URL after direct set");
        builder.Method = "POST";
        AssertEqual("POST", builder.Method, "Method after direct set");
        AssertEqual("https://updated.com", builder.Url, "URL preserved after method set");
    }

    public void TestFluentChaining()
    {
        using var builder = new RequestBuilder("https://api.example.com");
        using var withMethod = builder.WithMethod("PUT");
        AssertNotNull(withMethod, "WithMethod return");
        AssertEqual("PUT", withMethod.Method, "Method after first fluent step");

        using var withTimeout = withMethod.WithTimeout(60);
        AssertNotNull(withTimeout, "WithTimeout return");
        AssertEqual(60, withTimeout.Timeout, "Timeout after second fluent step");
        AssertEqual("PUT", withTimeout.Method, "Method preserved after timeout step");

        using var withRetryCount = withTimeout.WithRetryCount(3);
        AssertNotNull(withRetryCount, "WithRetryCount return");
        AssertEqual(3, withRetryCount.RetryCount, "Retry count after third fluent step");
        AssertEqual("PUT", withRetryCount.Method, "Final chained method");
        AssertEqual(60, withRetryCount.Timeout, "Final chained timeout");
    }

    public void TestWithMethodReturnsSameInstance()
    {
        using var builder = new RequestBuilder("https://example.com");
        using var returned = builder.WithMethod("PATCH");
        AssertEqual(builder.Timeout, returned.Timeout, "Timeout on original and returned builder");
        AssertEqual("PATCH", builder.Method, "Original builder observes WithMethod mutation");

        builder.Url = "https://updated.com";
        AssertEqual("https://updated.com", returned.Url, "Returned builder observes later mutation on original");
    }

    public void TestGetDescribe()
    {
        using var builder = new RequestBuilder("https://api.example.com");
        using var withMethod = builder.WithMethod("POST");
        using var withTimeout = withMethod.WithTimeout(45);
        var description = withTimeout.GetDescribe();
        AssertTrue(description.Contains("POST"), "Description after fluent method change contains POST");
        AssertTrue(description.Contains("45"), "Description after fluent timeout change contains 45");
    }
}
