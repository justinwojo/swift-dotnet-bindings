// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using DependencyService = SwiftBindingsTestLibDependency.DependencyService;

namespace RuntimeTestsApp.CrossModule;

/// <summary>
/// Extension members whose Swift names are keywords (<c>`case`</c>, <c>`default`</c>, <c>`repeat`</c>,
/// <c>`switch`</c>). The interface file spells them with backticks; the parser takes them unescaped, so a
/// protocol extension default is matched to its requirement-less conformer and a cross-module extension
/// method is bound, and each generated call reaches the Swift member under its Swift name. Every
/// member returns a value only it computes, so a call that reaches another member fails.
/// </summary>
public class KeywordNamedExtensionMemberTests : TestBase
{
    public KeywordNamedExtensionMemberTests(TestResults results) : base(results) { }

    public void TestKeywordNamedProtocolExtensionDefaultsReachTheirSwiftMembers()
    {
        using var conformer = new KeywordNamedConformer(4);
        AssertEqual(5, conformer.Get_case(), "Get_case is case(), base + 1");
        AssertEqual(7, conformer._default(3), "_default is default(for:), base + offset");
        AssertEqual(12, conformer.GetRepeat(), "GetRepeat is the repeat getter, base * 3");
    }

    public void TestKeywordNamedCrossModuleExtensionMethodReachesItsSwiftMember()
    {
        using var service = new DependencyService("Worker", true);
        AssertEqual(505, service._switch(5), "_switch is switch(_:), value + 500");
    }
}
