// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Runtime gate for <c>GenericCollectionElementSlots.swift</c>: a generic struct's collection
/// properties whose element is another generic struct bound to the parent's parameter. A collection
/// slot once projected without the parent's generic context, so these properties were skipped.
/// Each is read on a holder bound to a class and checked element by element.
/// </summary>
public class GenericCollectionElementSlotTests : TestBase
{
    public GenericCollectionElementSlotTests(TestResults results) : base(results) { }

    public void TestCollectionPropertiesOfABoundGenericElement()
    {
        using var first = new GceRef(identifier: 11);
        using var second = new GceRef(identifier: 22);
        using var holder = Functions.MakeGceHolder(first: first, second: second);

        using (var control = holder.FirstElement)
            AssertEqual(1, control!.Rank, "one level of nesting (the control)");

        var elements = holder.Elements;
        AssertEqual(2, elements.Count, "[GceElement<T>] count");
        using (var element = elements[1])
        {
            AssertEqual(2, element.Rank, "[GceElement<T>] element");
            using var value = element.Value;
            AssertEqual(22, value.Identifier, "[GceElement<T>] element's T");
        }

        var maybe = holder.MaybeElements;
        AssertTrue(maybe is not null, "[GceElement<T>]? is Some");
        AssertEqual(2, maybe!.Count, "[GceElement<T>]? count");
        using (var element = maybe[0])
        {
            using var value = element.Value;
            AssertEqual(11, value.Identifier, "[GceElement<T>]? element's T");
        }

        var byRank = holder.ElementsByRank;
        AssertEqual(2, byRank.Count, "[String: GceElement<T>] count");
        using (var element = byRank["2"])
        {
            using var value = element.Value;
            AssertEqual(22, value.Identifier, "[String: GceElement<T>] value's T");
        }

        (elements as IDisposable)?.Dispose();
        (maybe as IDisposable)?.Dispose();
        (byRank as IDisposable)?.Dispose();
    }
}
