// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.KeyPath;

/// <summary>
/// Route C siblings that close to one C# overload (<c>KeyPathRouteCSiblings.swift</c>). Each
/// Swift method binds under its own name and is the one Swift runs: the tracker's description
/// names the method that ran, for every Value type of the bag.
/// </summary>
public class KeyPathRouteCSiblingsTests : TestBase
{
    public KeyPathRouteCSiblingsTests(TestResults results) : base(results) { }

    public void TestFirstDeclaredSibling_KeepsTheSwiftName()
    {
        using var req = new RouteC_SiblingRequest<RouteC_Album>();
        RouteC_SortTracker.Reset();
        req.Sort(RouteC_AlbumSortBagKeyPaths.Title, ascending: true);
        AssertEqual("by:ascending:", RouteC_SortTracker.LastDescription.ToString(), "Sort(Title) runs sort(by:ascending:)");
        RouteC_SortTracker.Reset();
        req.Sort(RouteC_AlbumSortBagKeyPaths.Year, ascending: false);
        AssertEqual("by:ascending:", RouteC_SortTracker.LastDescription.ToString(), "Sort(Year) runs sort(by:ascending:)");
        AssertEqual(false, (bool)RouteC_SortTracker.LastAscending, "Sort(Year, false) carries its flag");
    }

    public void TestKeywordLabelledSibling_BindsAndReachesItsMethod()
    {
        // `sort(using:ascending:)` was dropped before; its label is a C# keyword, which the
        // trampoline must call by its Swift spelling.
        using var req = new RouteC_SiblingRequest<RouteC_Album>();
        RouteC_SortTracker.Reset();
        req.SortUsingAscending(RouteC_AlbumSortBagKeyPaths.Title, ascending: true);
        AssertEqual("using:ascending:", RouteC_SortTracker.LastDescription.ToString(), "SortUsingAscending(Title) runs sort(using:ascending:)");
        RouteC_SortTracker.Reset();
        req.SortUsingAscending(RouteC_AlbumSortBagKeyPaths.IsAvailable, ascending: true);
        AssertEqual("using:ascending:", RouteC_SortTracker.LastDescription.ToString(), "SortUsingAscending(IsAvailable) runs sort(using:ascending:)");
    }

    public void TestSiblingWithAnotherFlagLabel_BindsAndReachesItsMethod()
    {
        // `sort(by:descending:)` declared a second `Sort(KeyPath, bool)` before (CS0111).
        using var req = new RouteC_SiblingRequest<RouteC_Album>();
        RouteC_SortTracker.Reset();
        req.SortByDescending(RouteC_AlbumSortBagKeyPaths.Year, descending: true);
        AssertEqual("by:descending:", RouteC_SortTracker.LastDescription.ToString(), "SortByDescending(Year) runs sort(by:descending:)");
        AssertEqual(false, (bool)RouteC_SortTracker.LastAscending, "SortByDescending(Year, true) carries its flag");
    }
}
