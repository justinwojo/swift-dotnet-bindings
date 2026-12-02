// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// MARK: - KeyPath Route C siblings
//
// Three open-V sort methods that share a base name and close to the same C# overload,
// `Sort(KeyPath<Bag, V>, bool)`, for every Value type of the bag: `sort(by:ascending:)`,
// `sort(using:ascending:)` (whose label is a C# keyword) and `sort(by:descending:)`. Route C
// claimed its overloads on the C# spelling with the parameter names in it, so `sort(using:)`
// was dropped silently and `sort(by:descending:)` declared a second `Sort` with the first one's
// signature. Each must bind under a name of its own (labels first, never a numeric suffix) and
// reach its own Swift method, which records a distinct description in `RouteC_SortTracker`.

public class RouteC_SiblingRequest<Item: RouteC_Filterable> {
    public init() {}

    public final func sort<V>(by keyPath: KeyPath<Item.SortBag, V>, ascending: Bool) {
        RouteC_SortTracker.lastAscending = ascending
        RouteC_SortTracker.lastDescription = "by:ascending:"
    }

    public final func sort<V>(using keyPath: KeyPath<Item.SortBag, V>, ascending: Bool) {
        RouteC_SortTracker.lastAscending = ascending
        RouteC_SortTracker.lastDescription = "using:ascending:"
    }

    public final func sort<V>(by keyPath: KeyPath<Item.SortBag, V>, descending: Bool) {
        RouteC_SortTracker.lastAscending = !descending
        RouteC_SortTracker.lastDescription = "by:descending:"
    }
}
