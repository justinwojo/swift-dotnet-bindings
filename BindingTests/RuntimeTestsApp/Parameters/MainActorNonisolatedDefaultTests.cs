// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Parameters;

/// <summary>
/// Trimmed default-argument overloads of <c>nonisolated</c> members of a <c>@MainActor</c> class.
/// Each trimmed overload calls a Swift shim in an extension of the class, which inherits the
/// class's main-actor isolation unless it opts out with the member; a shim that kept it made
/// swiftc refuse the nonisolated wrapper's call, and verify-recover withdrew every such overload.
/// Every test calls the short form and checks that Swift evaluated its own default.
/// </summary>
public class MainActorNonisolatedDefaultTests : TestBase
{
    public MainActorNonisolatedDefaultTests(TestResults results) : base(results) { }

    public void TestNonisolatedInit_TrimmedOverloadUsesTheSwiftDefault()
    {
        using var host = new MainActorNonisolatedDefaults("n");
        AssertEqual("n", host.Name, "Trimmed nonisolated initializer preserves the supplied name");
        AssertEqual("autoauto", host.Token, "Trimmed nonisolated initializer evaluates the default token");

        using var explicitToken = new MainActorNonisolatedDefaults("n", "t");
        AssertEqual("t", explicitToken.Token, "Full nonisolated initializer preserves the supplied token");
        AssertEqual("p:n:t:end", explicitToken.Label("p"), "Trimmed nonisolated method evaluates the default suffix");
        AssertEqual("p:n:t:s", explicitToken.Label("p", "s"), "Full nonisolated method preserves the supplied suffix");

        AssertEqual("made:tag", MainActorNonisolatedDefaults.Make(), "Trimmed nonisolated static method evaluates the default tag");
        AssertEqual("made:x", MainActorNonisolatedDefaults.Make("x"), "Full nonisolated static method preserves the supplied tag");
    }

    public void TestIsolatedMethod_TrimmedOverloadKeepsTheClassIsolation()
    {
        // The harness runs tests on the main thread, which a main-actor member requires.
        using var host = new MainActorNonisolatedDefaults("n", "t");
        AssertEqual("p@n:main", host.IsolatedLabel("p"), "An isolated member's trimmed overload must still bind");
        AssertEqual("p@n:s", host.IsolatedLabel("p", "s"), "The full isolated method must pass the caller's value through");
    }
}
