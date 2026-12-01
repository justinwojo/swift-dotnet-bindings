// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using Swift.Foundation;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.ErrorHandling;

/// <summary>
/// `any Error` as a type argument: a returned <c>Result&lt;T, any Error&gt;</c> reads its failure as
/// an <see cref="AnyError"/>, and <c>[any Error]</c> crosses both ways as a runtime array of
/// <see cref="AnyError"/>. The failure read out of a Result holds its own reference to the Swift error, so it
/// stays valid after the Result is disposed and releasing it is what lets the error go. The
/// fixture's class-backed error counts its live instances, which is how these tests tell a kept
/// error from a released one without touching freed memory.
/// </summary>
public class ResultAnyErrorArgumentsTests : TestBase
{
    public ResultAnyErrorArgumentsTests(TestResults results) : base(results) { }

    public void TestReturnedResultSuccessCarriesItsValue()
    {
        using var courier = new ResultArgumentCourier();
        using var result = courier.Deliver(21);

        AssertTrue(result.IsSuccess, "a non-negative value succeeds");
        AssertEqual((nint)42, result.Success);
        AssertFalse(result.TryGetFailure(out _), "a success has no failure");
    }

    public void TestReturnedResultFailureReadsAsAnyError()
    {
        using var courier = new ResultArgumentCourier();
        using var result = courier.Greet("");

        AssertTrue(result.IsFailure, "an empty name fails");
        AssertTrue(result.TryGetFailure(out var error), "the failure arm is readable");
        using (error)
        {
            AssertTrue(error!.LocalizedDescription.Contains("empty"),
                $"the value-backed error describes its case, got \"{error.LocalizedDescription}\"");
        }

        using var greeting = courier.Greet("ada");
        using var text = greeting.Success;
        AssertEqual("hello ada", text.ToString());
    }

    /// <summary>
    /// The failure a caller reads out holds its own reference: disposing the Result leaves the error
    /// alive and usable, and disposing the failure releases it.
    /// </summary>
    public void TestFailureOutlivesTheResultItCameFrom()
    {
        using var courier = new ResultArgumentCourier();
        var baseline = CountedResultFailure.LiveCount;

        AnyError failure;
        using (var result = courier.Deliver(-7))
        {
            AssertEqual(baseline + 1, CountedResultFailure.LiveCount, "the Result holds the error it carries");
            failure = result.Failure;
        }
        ForceGC();

        AssertEqual(baseline + 1, CountedResultFailure.LiveCount,
            "the failure read out of the Result keeps the error alive after the Result is disposed");
        AssertEqual((nint)(-7), courier.Code(failure),
            "the kept failure still reaches Swift as the error it was");
        AssertEqual(baseline + 1, CountedResultFailure.LiveCount, "passing the failure back does not consume it");

        failure.Dispose();
        AssertEqual(baseline, CountedResultFailure.LiveCount, "disposing the failure releases the error");
    }

    /// <summary>
    /// Each read of the failure is its own reference: two reads are released independently.
    /// </summary>
    public void TestEachFailureReadIsItsOwnReference()
    {
        using var courier = new ResultArgumentCourier();
        var baseline = CountedResultFailure.LiveCount;

        using (var result = courier.Deliver(-3))
        {
            var first = result.Failure;
            var second = result.Failure;
            first.Dispose();
            AssertEqual((nint)(-3), courier.Code(second),
                "disposing one read leaves the other usable");
            second.Dispose();
            AssertEqual(baseline + 1, CountedResultFailure.LiveCount, "the Result still holds its error");
        }

        AssertEqual(baseline, CountedResultFailure.LiveCount, "nothing outlives the Result and its reads");
    }

    /// <summary>
    /// An array of errors is read and written one boxed error per element: every element past the
    /// first reaches Swift as the error Swift made, and an array built in C# from read elements does too.
    /// </summary>
    public void TestErrorArrayRoundTripsThroughSwift()
    {
        using var courier = new ResultArgumentCourier();
        var baseline = CountedResultFailure.LiveCount;

        using (var errors = courier.Failures(new nint[] { 3, 4, 5 }))
        {
            AssertEqual(3, errors.Count);
            AssertEqual((nint)12, courier.SumCodes(errors), "each element reaches Swift as the error Swift made");

            var elements = new[] { errors[0], errors[1], errors[2] };
            try
            {
                AssertEqual((nint)5, courier.Code(elements[2]), "an element read out is the error at its own index");
                using var subset = new SwiftArray<AnyError>(elements.Skip(1));
                AssertEqual((nint)9, courier.SumCodes(subset), "an array built from read elements crosses as well");
            }
            finally
            {
                foreach (var element in elements)
                    element.Dispose();
            }
        }

        AssertEqual(baseline, CountedResultFailure.LiveCount, "the array and its elements release every error");
    }
}
