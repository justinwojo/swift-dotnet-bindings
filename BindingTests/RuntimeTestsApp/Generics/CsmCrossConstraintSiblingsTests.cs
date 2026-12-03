// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Generic siblings constrained to different protocols (<c>CsmCrossConstraintSiblings.swift</c>).
/// A key conforming to both protocols closes both siblings to one C# signature, so the later one
/// binds under its labels (<c>PickFrom</c>, <c>LoadFromAsync</c>) and each call reaches its own
/// Swift method: <c>by:</c> reads the key's name value, <c>from:</c> its index value (ten times it).
/// </summary>
public class CsmCrossConstraintSiblingsTests : TestBase
{
    public CsmCrossConstraintSiblingsTests(TestResults results) : base(results) { }

    public void TestSyncSiblings_SharedConformer_EachReachItsOwnMethod()
    {
        using var store = new CsmCrossConstraintStore();
        using var both = new CsmCrossBothKey(value: 7);
        AssertEqual(1007, store.Pick(both), "pick(by:) over a key conforming to both");
        AssertEqual(2070, store.PickFrom(both), "pick(from:) over a key conforming to both");

        using var name = new CsmCrossNameKey(value: 3);
        using var index = new CsmCrossIndexKey(value: 3);
        AssertEqual(1003, store.Pick(name), "pick(by:) over a name-only key");
        AssertEqual(2030, store.Pick(index), "pick(from:) over an index-only key");
    }

    public async Task TestAsyncSiblings_SharedConformer_EachReachItsOwnMethod()
    {
        using var store = new CsmCrossConstraintStore();
        using var both = new CsmCrossBothKey(value: 5);
        AssertEqual(3005, await WithTimeout(store.LoadAsync(both), DefaultAsyncTimeout), "load(by:) over a key conforming to both");
        AssertEqual(4050, await WithTimeout(store.LoadFromAsync(both), DefaultAsyncTimeout), "load(from:) over a key conforming to both");

        using var index = new CsmCrossIndexKey(value: 2);
        AssertEqual(4020, await WithTimeout(store.LoadAsync(index), DefaultAsyncTimeout), "load(from:) over an index-only key");
    }
}
