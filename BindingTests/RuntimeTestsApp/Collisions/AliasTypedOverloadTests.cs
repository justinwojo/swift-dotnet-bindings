// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Collisions;

/// <summary>
/// Runtime gate for <c>AliasTypedOverloads.swift</c>: overloads with the same labels whose differing
/// parameter one of them spells through a typealias. The aliased overload once took its sibling's
/// parameter name and default value. Each overload is called with a named argument, so a name bleed
/// fails the build of this app, and each default is checked to be the overload's own.
/// </summary>
public class AliasTypedOverloadTests : TestBase
{
    public AliasTypedOverloadTests(TestResults results) : base(results) { }

    public void TestAliasedOverloadKeepsItsOwnParameterName()
    {
        var payload = new AliasOverloadPayload(weight: 5);
        AssertEqual("p:5", AliasOverloadDescriber.Describe(item: payload, prefix: "p"), "aliased overload takes `item`");
        AssertEqual("p#9", AliasOverloadDescriber.Describe(count: 9, prefix: "p"), "plain overload takes `count`");
    }

    public void TestEachOverloadKeepsItsOwnDefault()
    {
        var payload = new AliasOverloadPayload(weight: 5);
        AssertEqual("item:5", AliasOverloadDescriber.Describe(item: payload), "aliased overload's own default");
        AssertEqual("count#9", AliasOverloadDescriber.Describe(count: 9), "plain overload's own default");
    }
}
