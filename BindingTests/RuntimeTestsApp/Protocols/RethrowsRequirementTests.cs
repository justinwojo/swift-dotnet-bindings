// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Pairs with <c>BindingTests/Sources/SwiftBindingsTestLib/Protocols/RethrowsRequirement.swift</c>.
/// A protocol with a <c>rethrows</c> requirement: the generated conformance's stub must be
/// <c>rethrows</c>, or the conformance does not compile and every member taking the protocol is
/// withdrawn with it.
/// </summary>
public class RethrowsRequirementTests : TestBase
{
    public RethrowsRequirementTests(TestResults results) : base(results) { }

    public void TestRethrowsRequirement_ConformerReachesSwiftThroughTheProtocol()
    {
        using var writer = new MemoryJournalWriter("ledger");

        AssertEqual("ledger", TestLibFunctions.JournalWriterName(writer),
            "Swift read the name through the protocol");
    }
}
