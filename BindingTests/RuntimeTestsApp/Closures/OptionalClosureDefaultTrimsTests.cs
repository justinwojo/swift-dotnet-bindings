// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Closures;

/// <summary>
/// Pairs with <c>BindingTests/Sources/SwiftBindingsTestLib/Closures/OptionalClosureDefaultTrims.swift</c>.
/// A method whose trailing defaults are optional closures no bridge carries binds through its
/// shorter forms only. A form that kept one of those closures could not compile, and it took the
/// others down with it.
/// </summary>
public class OptionalClosureDefaultTrimsTests : TestBase
{
    public OptionalClosureDefaultTrimsTests(TestResults results) : base(results) { }

    public void TestOptionalClosureDefaultTrims_ShorterFormsBind()
    {
        using var fetcher = new TicketFetcher();
        using var source = new FetchPath("/a");

        using var first = fetcher.Fetch(source);
        AssertEqual("/a|0|true|true", first.Summary, "every default was Swift's");

        using var second = fetcher.Fetch(source, 3);
        AssertEqual("/a|3|true|true", second.Summary, "the retry count reached Swift");
    }
}
