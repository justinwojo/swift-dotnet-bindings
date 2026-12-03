// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Async specializations whose siblings close to one C# signature (<c>CsmAsyncSiblingNames.swift</c>).
/// Every sibling binds under a name of its own and reaches its own Swift method with the right
/// conformer: each method adds a distinct base, and the Beta key scales its value by ten.
/// </summary>
public class CsmAsyncSiblingNamesTests : TestBase
{
    public CsmAsyncSiblingNamesTests(TestResults results) : base(results) { }

    public async Task TestMethodGenericSiblings_EachReachItsOwnMethod()
    {
        using var store = new CsmAsyncSiblingStore();
        using var alpha = new CsmAsyncAlphaKey(value: 7);
        using var beta = new CsmAsyncBetaKey(value: 7);

        AssertEqual(1007, await WithTimeout(store.LoadAsync(alpha), DefaultAsyncTimeout), "load(by:) over Alpha");
        AssertEqual(1070, await WithTimeout(store.LoadAsync(beta), DefaultAsyncTimeout), "load(by:) over Beta");
        AssertEqual(2007, await WithTimeout(store.LoadFromAsync(alpha), DefaultAsyncTimeout), "load(from:) over Alpha");
        AssertEqual(2070, await WithTimeout(store.LoadFromAsync(beta), DefaultAsyncTimeout), "load(from:) over Beta");
        AssertEqual(3007, await WithTimeout(store.FetchAsync(alpha), DefaultAsyncTimeout), "fetch(_:) over Alpha");
        AssertEqual(4070, await WithTimeout(store.FetchAsyncWithKAsync(beta), DefaultAsyncTimeout), "fetchAsync(_:) over Beta");
    }

    public async Task TestSameSignatureOnAnotherType_StillBinds()
    {
        // CsmAsyncSiblingMirror.load(by:) was refused as a duplicate of the store's.
        using var mirror = new CsmAsyncSiblingMirror();
        using var beta = new CsmAsyncBetaKey(value: 3);
        AssertEqual(5030, await WithTimeout(mirror.LoadAsync(beta), DefaultAsyncTimeout), "Mirror.load(by:) over Beta");
    }

    public async Task TestSpecializationBesideAProperty_StepsAroundItAsTheOrdinaryMethodDoes()
    {
        // load(from:) is named LoadFrom apart from load(by:), and the loadFrom property holds that
        // name, so its specializations step around it as the ordinary loadFrom(_:) does
        // (LoadFromMethodAsync); over Alpha that signature is the ordinary method's, so the
        // specialization takes its parameter's name.
        using var store = new CsmAsyncPropertyNameStore();
        using var alpha = new CsmAsyncAlphaKey(value: 4);
        using var beta = new CsmAsyncBetaKey(value: 4);
        AssertEqual(9, store.LoadFrom, "the loadFrom property");
        AssertEqual(6004, await WithTimeout(store.LoadFromMethodAsync(alpha), DefaultAsyncTimeout), "the ordinary loadFrom(_:)");
        AssertEqual(7004, await WithTimeout(store.LoadAsync(alpha), DefaultAsyncTimeout), "load(by:) over Alpha");
        AssertEqual(8004, await WithTimeout(store.LoadFromWithKAsync(alpha), DefaultAsyncTimeout), "load(from:) over Alpha");
        AssertEqual(8040, await WithTimeout(store.LoadFromMethodAsync(beta), DefaultAsyncTimeout), "load(from:) over Beta");
#pragma warning disable CS0618 // the name the specialization emitted under before, kept as an obsolete forwarder
        AssertEqual(8040, await WithTimeout(store.LoadFromAsync(beta), DefaultAsyncTimeout), "load(from:) over Beta, former name");
#pragma warning restore CS0618
    }

    public async Task TestGenericParentSiblings_EachReachItsOwnMethod()
    {
        using var box = Functions.MakeStringCsmAsyncSiblingBox(@base: 10);
        AssertEqual(1013, await WithTimeout(box.DescribeAsync("abc"), DefaultAsyncTimeout), "describe(by:)");
        AssertEqual(2014, await WithTimeout(box.DescribeFromWithStringAsync("abcd"), DefaultAsyncTimeout), "describe(from:)");
        AssertEqual(3012, await WithTimeout(box.DescribeAsyncWithStringAsync("ab"), DefaultAsyncTimeout), "describeAsync(_:)");
#pragma warning disable CS0618 // the name describeAsync(_:) emitted under before, kept as an obsolete forwarder
        AssertEqual(3012, await WithTimeout(box.DescribeAsyncAsync("ab"), DefaultAsyncTimeout), "describeAsync(_:), former name");
#pragma warning restore CS0618
        AssertEqual(4011, await WithTimeout(box.DescribeWithStringAsync("a"), DefaultAsyncTimeout), "describe(_:)");

        using var intBox = Functions.MakeIntCsmAsyncSiblingBox(@base: 20);
        AssertEqual(2025, await WithTimeout(intBox.DescribeFromWithStringAsync("hello"), DefaultAsyncTimeout), "describe(from:) on the Int pairing");
    }
}
