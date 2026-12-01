// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Foundation;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Closures;

/// <summary>
/// Defaulted parameters on members the method closure bridge carries. The bridge's primary form
/// leaves every defaulted parameter to Swift; the form beside it takes them, so a consumer can pass
/// the value the default would replace. A defaulted non-optional closure gets a form without it, so
/// Swift runs its own default.
/// </summary>
public class ClosureBridgeArityTests : TestBase
{
    public ClosureBridgeArityTests(TestResults results) : base(results) { }

    public void TestClosureBridge_ShortFormUsesSwiftDefaults()
    {
        using var host = new ClosureBridgeArityHost();
        bool completed = false;
        AnyError? error = null;

        var result = host.Fetch("abc", err => { completed = true; error = err; });

        AssertEqual(1006, result, "scale defaulted to 2 and cached to true");
        AssertTrue(completed, "the completion ran");
        AssertTrue(error is null, "a cached fetch completes without an error");
    }

    public void TestClosureBridge_FullFormPassesDefaultedParameters()
    {
        using var host = new ClosureBridgeArityHost();
        AnyError? error = null;
        bool completed = false;

        var result = host.Fetch("abc", 5, false, err => { completed = true; error = err; });

        AssertEqual(15, result, "the passed scale and cached values reached Swift");
        AssertTrue(completed, "the completion ran");
        AssertNotNull(error, "an uncached fetch completes with an error");
    }

    public void TestClosureBridge_StaticFullForm()
    {
        AssertEqual(7, ClosureBridgeArityHost.Total(2, _ => { }), "bonus defaulted to 5");
        AssertEqual(11, ClosureBridgeArityHost.Total(2, 9, _ => { }), "the passed bonus reached Swift");
    }

    public void TestClosureBridge_FreeFunctionFullForm()
    {
        AssertEqual(12, TestLibFunctions.ClosureBridgeArityScale(4, _ => { }), "factor defaulted to 3");
        AssertEqual(20, TestLibFunctions.ClosureBridgeArityScale(4, 5, _ => { }), "the passed factor reached Swift");
    }

    public void TestClosureBridge_DefaultedClosureCanBeLeftOut()
    {
        using var host = new ClosureBridgeArityHost();

        var result = host.Store("secret", "me");

        AssertEqual(9, result, "the call reached Swift without a completion");
        AssertEqual("me:secret", host.Stored, "the value was stored");
    }

    public void TestClosureBridge_DefaultedClosureCanStillBePassed()
    {
        using var host = new ClosureBridgeArityHost();
        int completions = 0;

        var result = host.Store("secret", "me", err => { if (err is null) completions++; });

        AssertEqual(9, result, "the call reached Swift");
        AssertEqual(1, completions, "the passed completion ran once without an error");
    }

    public void TestClosureBridge_OptionalDefaultedClosureTakesNull()
    {
        // An optional closure's delegate is nullable, so null leaves it to Swift.
        using var host = new ClosureBridgeArityHost();

        var result = host.Remove("me", null);

        AssertEqual(2, result, "the call reached Swift");
        AssertEqual(1, host.Completions, "Swift saw no completion");
    }

    public void TestClosureBridge_UncarriableDefaultStaysWithSwift()
    {
        using var host = new ClosureBridgeArityHost();

        var result = host.Lookup("ab", _ => { });

        AssertEqual(5, result, "weights defaulted to [3]");
    }

    public void TestConstructor_UncarriableOptionalClosureIsLeftToNil()
    {
        // The constructor wrapper cannot carry the Optional async closure, so the binding's
        // constructor takes only the values and Swift receives nil for the closure. The report
        // records the closure as withheld.
        using var host = new ClosureBridgeArityInitHost(new[] { 1, 2, 3 });

        AssertEqual(6, host.Total, "the values reached Swift");
        AssertFalse(host.HasTransform, "Swift received nil for the closure");
    }
}
