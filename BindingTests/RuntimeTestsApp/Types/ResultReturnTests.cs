// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Types;

/// <summary>
/// Tests for Result&lt;T,E&gt; return value marshalling.
/// Verifies that Swift methods returning Result types are correctly
/// transported through the @_cdecl boundary via UnsafeRawPointer.
/// </summary>
public class ResultReturnTests : TestBase
{
    public ResultReturnTests(TestResults results) : base(results) { }

    public void TestResultIntSuccessAndFailure()
    {
        using var test = new ResultReturnTest();

        using (var result = test.GetSuccessInt())
        {
            AssertTrue(result.IsSuccess, "GetSuccessInt: success arm");
            AssertEqual(SwiftResultCase.Success, result.Case, "GetSuccessInt: Success case");
            AssertEqual(42, result.Success, "GetSuccessInt: payload");
        }

        using (var result = test.GetFailureInt())
        {
            AssertTrue(result.IsFailure, "GetFailureInt: failure arm");
            AssertEqual(SwiftResultCase.Failure, result.Case, "GetFailureInt: Failure case");
        }
    }

    public void TestResultPayloadSuccessAndFailure()
    {
        using var test = new ResultReturnTest();

        using (var result = test.GetSuccessPayload())
        {
            AssertTrue(result.IsSuccess, "GetSuccessPayload: success arm");
            using var payload = result.Success;
            AssertEqual("hello", payload.Value.ToString(), "GetSuccessPayload: Swift object content");
        }

        using (var result = test.GetFailurePayload())
            AssertTrue(result.IsFailure, "GetFailurePayload: failure arm");
    }

    public void TestResultStaticMethod()
    {
        using var result = ResultReturnTest.GetStaticSuccess();
        AssertTrue(result.IsSuccess, "staticSuccess() should be success");
        AssertEqual(99, result.Success, "Static success value should be 99");
    }

    public void TestResultProperty()
    {
        using var test = new ResultReturnTest();
        using var result = test.CurrentResult;
        AssertTrue(result.IsSuccess, "currentResult should be success");
        AssertEqual(7, result.Success, "Property result value should be 7");
    }
}
