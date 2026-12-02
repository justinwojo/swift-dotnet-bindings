// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// A specialization of a generic reader beside a concrete-metatype overload. See
/// <c>BindingTests/Sources/SwiftBindingsTestLib/Generics/OverloadPinningFollowUps.swift</c>.
///
/// <para><c>read&lt;T&gt;(_: T.Type = T.self, atIndex:)</c> sits beside a concrete
/// <c>read(_: VendedTimestamp.Type = VendedTimestamp.self, atIndex:)</c>. The specialization's
/// wrapper spells <c>VendedFlag.self</c>, which no <c>VendedTimestamp.Type</c> parameter takes, so
/// the call cannot land on the concrete overload. Before the fix the call planner could not tell a
/// struct's metatype from another's and refused every specialization, so
/// <c>ReadSwiftBindingsTestLibVendedFlag</c> did not exist.</para>
/// </summary>
public class OverloadPinningFollowUpsTests : TestBase
{
    public OverloadPinningFollowUpsTests(TestResults results) : base(results) { }

    public void TestSpecializationReachesTheGenericReader()
    {
        using var reader = new PinnedCellReader();
        using var flag = reader.ReadSwiftBindingsTestLibVendedFlag(0);
        AssertTrue(flag.IsOn, "the integer column 7 reads as a set flag");
    }

    public void TestSpecializationCarriesTheGenericReadersError()
    {
        using var reader = new PinnedCellReader();
        AssertThrows<Exception>(() => reader.ReadSwiftBindingsTestLibVendedFlag(2).Dispose(),
            "a string column is no flag, so the generic reader throws");
    }
}
