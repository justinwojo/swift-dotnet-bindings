// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Internal;

/// <summary>
/// Pairs with <c>BindingTests/Sources/SwiftBindingsTestLib/Internal/NestedMemberAccess.swift</c>.
/// Two nested <c>SealedBox</c> types share a leaf name, and one has a <c>@usableFromInline
/// internal init(combined:)</c>. Member access used to be read from the interface under the leaf
/// name, so that internal initializer withdrew the public <c>init(combined:)</c> of both boxes and
/// neither could be rebuilt from its combined form. Calling each public initializer proves it
/// binds and reaches Swift (each box transforms the value, so a wrong entry point shows).
/// </summary>
public class NestedMemberAccessTests : TestBase
{
    public NestedMemberAccessTests(TestResults results) : base(results) { }

    public void TestFrozenBoxPublicInitializer_BindsBesideASiblingsInternalOne()
    {
        using var box = new NestedAccessSealA.SealedBox(21);
        AssertEqual(42, box.Tag, "init(combined:) doubles the value");
    }

    public void TestPublicInitializer_BindsBesideAUsableFromInlineOverload()
    {
        using var box = new NestedAccessSealB.Mode.SealedBox(41);
        AssertEqual(42, box.Tag, "init(combined:) stores the incremented value through the internal overload");
    }
}
