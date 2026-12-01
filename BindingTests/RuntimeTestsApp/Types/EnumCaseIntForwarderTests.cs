// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Types;

/// <summary>
/// A payload-case factory whose associated value is <c>Swift.Int</c> surfaces the ABI-accurate
/// <c>nint</c> parameter. The generated factory ALSO emits an additive <c>int</c> convenience
/// forwarder — the enum-case factory bypasses <c>NativeIntOverloadEmitter</c> (which runs only
/// through the method post-processor), so without it the int overload every other native-int API
/// gets would be missing here. These tests confirm the forwarder round-trips the value through the
/// <c>(nint)</c> cast → primary factory delegation.
/// </summary>
public class EnumCaseIntForwarderTests : TestBase
{
    public EnumCaseIntForwarderTests(TestResults results) : base(results) { }

    public void TestIntForwarder_RoundTripsPayload()
    {
        foreach (int count in new[] { 42, -7 })
        {
            using var budget = RetryBudget.Limited(count);
            AssertEqual(count, budget.RawCount, $"Limited(int {count}): payload survives the signed nint cast");
        }
    }

}
