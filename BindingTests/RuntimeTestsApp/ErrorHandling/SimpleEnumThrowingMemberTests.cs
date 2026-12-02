// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.ErrorHandling;

/// <summary>
/// Throwing members of an enum projected as a C# enum bind as members of its extensions class and
/// report a Swift throw the way every other synchronous throwing member does: as
/// <c>SwiftException&lt;TError&gt;</c> carrying the thrown error's payload. Each member is called
/// once on an input it accepts, to pin the value it returns, and once on an input it rejects, to pin
/// the exception and the code the Swift side put in it. Covers static and instance methods returning
/// the enum, a scalar, a string and nothing, and throwing getters, instance and static.
/// </summary>
public class SimpleEnumThrowingMemberTests : TestBase
{
    public SimpleEnumThrowingMemberTests(TestResults results) : base(results) { }

    public void TestStaticMethodReturningTheEnum()
    {
        AssertEqual(SimpleEnumThrowingLevel.Medium, SimpleEnumThrowingLevelExtensions.Parse("medium"),
            "a name the parser knows must come back as its case");
        AssertEqual(SimpleEnumThrowingLevel.High, SimpleEnumThrowingLevelExtensions.Parse("high"),
            "a second case must come back distinctly");
        AssertRejected(() => SimpleEnumThrowingLevelExtensions.Parse("nope"), 4,
            "an unknown name must throw with its length");
    }

    public void TestStaticMethodReturningAString()
    {
        AssertEqual("low", SimpleEnumThrowingLevelExtensions.Name(1), "the level's name must round-trip");
        AssertRejected(() => SimpleEnumThrowingLevelExtensions.Name(9), 9,
            "a code that names no level must throw with that code");
    }

    public void TestStaticVoidMethod()
    {
        SimpleEnumThrowingLevelExtensions.Validate(5);
        AssertRejected(() => SimpleEnumThrowingLevelExtensions.Validate(-2), -2,
            "a non-positive code must throw with that code");
    }

    public void TestInstanceMethodReturningAScalar()
    {
        AssertEqual((nint)6, SimpleEnumThrowingLevel.Medium.Weight(3), "the raw value times the scale");
        AssertRejected(() => SimpleEnumThrowingLevel.Medium.Weight(-5), -5,
            "a negative scale must throw with that scale");
    }

    public void TestInstanceMethodReturningTheEnum()
    {
        AssertEqual(SimpleEnumThrowingLevel.High, SimpleEnumThrowingLevel.Medium.Next(),
            "the level above medium");
        AssertRejected(() => SimpleEnumThrowingLevel.High.Next(), 99,
            "there is no level above high");
    }

    public void TestInstanceMethodReturningAString()
    {
        AssertEqual("level: low", SimpleEnumThrowingLevel.Low.Label("level: "),
            "the prefix must reach Swift and the name come back");
        AssertRejected(() => SimpleEnumThrowingLevel.Low.Label(""), 0, "an empty prefix must throw");
    }

    public void TestInstanceThrowingGetters()
    {
        AssertEqual((nint)2, SimpleEnumThrowingLevel.Medium.GetCheckedRank(), "the raw value");
        AssertRejected(() => SimpleEnumThrowingLevel.High.GetCheckedRank(), 3,
            "reading the rank of high must throw");

        AssertEqual("high", SimpleEnumThrowingLevel.High.GetCheckedName(), "the level's name");
        AssertRejected(() => SimpleEnumThrowingLevel.Low.GetCheckedName(), 1,
            "reading the name of low must throw");
    }

    public void TestStaticThrowingGetters()
    {
        TestLibFunctions.SetSimpleEnumThrowingStaticReadsFail(false);
        try
        {
            AssertEqual(SimpleEnumThrowingLevel.Medium, SimpleEnumThrowingLevelExtensions.Preferred,
                "the preferred level");
            AssertEqual("three levels", SimpleEnumThrowingLevelExtensions.Summary, "the summary");

            TestLibFunctions.SetSimpleEnumThrowingStaticReadsFail(true);
            AssertRejected(() => _ = SimpleEnumThrowingLevelExtensions.Preferred, 7,
                "reading the preferred level must throw while reads fail");
            AssertRejected(() => _ = SimpleEnumThrowingLevelExtensions.Summary, 8,
                "reading the summary must throw while reads fail");
        }
        finally
        {
            TestLibFunctions.SetSimpleEnumThrowingStaticReadsFail(false);
        }
    }

    // Runs the action, requires it to throw the typed exception, and requires the payload to be the
    // `rejected` case carrying `expectedCode`. Catching plain SwiftException first names what
    // actually arrived when the typed shape is missing.
    private void AssertRejected(Action action, int expectedCode, string because)
    {
        SwiftException<SimpleEnumMemberError>? typed = null;
        try
        {
            action();
        }
        catch (SwiftException<SimpleEnumMemberError> ex)
        {
            typed = ex;
        }
        catch (SwiftException ex)
        {
            AssertTrue(false, $"{because}: expected SwiftException<SimpleEnumMemberError>, got {ex.GetType().Name}: {ex.Message}");
            return;
        }

        if (typed is null)
        {
            AssertTrue(false, $"{because}: the call returned instead of throwing");
            return;
        }

        using var payload = typed.Error;
        AssertNotNull(payload, $"{because}: the error payload must be marshalled");
        AssertEqual(SimpleEnumMemberError.CaseTag.Rejected, payload!.Tag, $"{because}: the thrown case");
        AssertTrue(payload.TryGetRejected(out var code), $"{because}: the associated value must be readable");
        AssertEqual(expectedCode, code, $"{because}: the associated value");
    }
}
