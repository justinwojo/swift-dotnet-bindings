// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Which member owns a name when a concrete specialization takes the shared method name and keeps
/// its former name as an obsolete forwarder (<c>CsmNameOwnership.swift</c>). Each Swift method
/// returns its own base plus a value read from its argument, so a name that binds the wrong member
/// fails here: the forwarder must reach the renamed specialization, and a name another member owns
/// must reach that member.
/// </summary>
public class CsmNameOwnershipTests : TestBase
{
    public CsmNameOwnershipTests(TestResults results) : base(results) { }

    public void TestLabelSiblings_FirstKeepsItsFormerNameBesideTheLabelledSibling()
    {
        using var store = new CsmDisposeOverloads();
        using var color = new ColorAttribute("color", "red");
        AssertEqual(5005, store.DisposeSwift(color), "dispose(by:) under the shared name");
        AssertEqual(6005, store.DisposeFrom(color), "dispose(from:) under its labels");
#pragma warning disable CS0618
        AssertEqual(5005, store.Dispose(color), "the former name forwards to dispose(by:)");
#pragma warning restore CS0618
    }

    public void TestConcreteSibling_HoldsTheSharedNameForItsKey()
    {
        using var store = new CsmDisposeBesideConcrete();
        using var name = new CsmCrossNameKey(value: 3);
        AssertEqual(7003, store.DisposeSwift(name), "the non-generic dispose(with:) owns DisposeSwift(CsmCrossNameKey)");
        AssertEqual(8003, store.Dispose(name), "the specialization for that key keeps Dispose");

        using var both = new CsmCrossBothKey(value: 7);
        AssertEqual(8007, store.DisposeSwift(both), "the specialization for another key takes the shared name");
#pragma warning disable CS0618
        AssertEqual(8007, store.Dispose(both), "and keeps Dispose as its forwarder");
#pragma warning restore CS0618
    }

    public async Task TestAsyncSiblingUnderAnotherConstraint_LeavesTheSyncNameAlone()
    {
        using var store = new CsmLaneSiblings();
        using var both = new CsmCrossBothKey(value: 7);
        AssertEqual(1207, store.Pick(both), "pick(by:) keeps Pick");
        AssertEqual(1170, await WithTimeout(store.PickAsync(both), DefaultAsyncTimeout), "pick(from:) on the async lane");

        using var name = new CsmCrossNameKey(value: 4);
        AssertEqual(1204, store.Pick(name), "pick(by:) over a name-only key");
    }

    public async Task TestAsyncFormerName_ForwardsBesideAnOverloadOfAnotherArity()
    {
        using var store = new CsmAsyncFormerNameStore();
        AssertEqual(9, store.Load, "the property that moves the specialization");

        using var name = new CsmCrossNameKey(value: 2);
        AssertEqual(1302, await WithTimeout(store.LoadMethodAsync(name), DefaultAsyncTimeout), "load(_:) under the collision rename");
#pragma warning disable CS0618
        AssertEqual(1302, await WithTimeout(store.LoadAsync(name), DefaultAsyncTimeout), "the former name forwards to load(_:)");
#pragma warning restore CS0618
        AssertEqual(1405, await WithTimeout(store.LoadAsync(2, 3), DefaultAsyncTimeout), "loadAsync(_:other:) keeps its own name");
    }
}
