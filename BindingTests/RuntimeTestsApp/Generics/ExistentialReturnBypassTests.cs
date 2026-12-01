// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Runtime tests for ExistentialBypassEmitter non-void return support (#12). Covers
/// methods with an omittable existential-in-bound-generic parameter
/// (e.g. `[any Equatable] = []`) that ALSO return `any Describable`. Exercises both
/// the class and struct branches of the bypass emitter.
/// </summary>
public class ExistentialReturnBypassTests : TestBase
{
    public ExistentialReturnBypassTests(TestResults results) : base(results) { }

    public void TestClassHostMakeItemReturnsExistential()
    {
        var host = new ExistentialReturnBypassHost("classy");
        var item = host.MakeItem();
        AssertNotNull(item, "MakeItem returned non-null IDescribable");
    }

    public void TestClassHostMakeItemDescribe()
    {
        var host = new ExistentialReturnBypassHost("classy");
        var item = host.MakeItem();
        AssertEqual("[erb] classy", item.GetDescribe(), "Class host describe matches stored SimpleItem");
    }

    public void TestStructHostMakeItemReturnsExistential()
    {
        using var host = new ExistentialReturnBypassStructHost("structured");
        var item = host.MakeItem();
        AssertNotNull(item, "Struct host MakeItem returned non-null IDescribable");
    }

    public void TestStructHostMakeItemDescribe()
    {
        using var host = new ExistentialReturnBypassStructHost("structured");
        var item = host.MakeItem();
        AssertEqual("[erb-s] structured", item.GetDescribe(), "Struct host describe matches stored SimpleItem");
    }

    // A defaulted `[any Equatable]` parameter on a method whose return the bypass does not write
    // binds as the call that leaves the argument to Swift, returning through ordinary marshalling.

    public void TestRecoveredStructReturnRoundTrips()
    {
        using var host = new ExistentialReturnRecoveryHost("north");
        using var summary = host.Summarize(4);
        AssertEqual("north", summary.Label, "struct return carries the host's label");
        AssertEqual(4, summary.Count, "struct return carries the count Swift computed");
    }

    public void TestRecoveredStringReturnRoundTrips()
    {
        using var host = new ExistentialReturnRecoveryHost("north");
        AssertEqual("p:north:0", host.Describe("p"), "string return built by Swift");
    }

    public void TestRecoveredClassReturnOutlivesTheHost()
    {
        ExistentialReturnTicket ticket;
        using (var host = new ExistentialReturnRecoveryHost("south"))
        {
            ticket = host.IssueTicket(41);
        }
        ForceGC();
        using var kept = ticket;
        AssertEqual(41, ticket.Code, "class return keeps its stored code");
        AssertEqual("south", ticket.Owner, "class return keeps its stored owner");
    }

    public void TestRecoveredThrowingCallReturnsAndThrows()
    {
        using var host = new ExistentialReturnRecoveryHost("east");
        AssertEqual((nint)7, host.CheckedCount(7), "throwing call returns its value");
        AssertThrows<Swift.Runtime.SwiftException>(() => host.CheckedCount(-1), "throwing call surfaces the Swift error");
    }

    public void TestRecoveredStaticCallReturnsStruct()
    {
        using var summary = ExistentialReturnRecoveryHost.DefaultSummary("west");
        AssertEqual("west", summary.Label, "static struct return carries its label");
        AssertEqual(0, summary.Count, "static struct return counts the default filters");
    }

    public void TestRecoveredStringReturnOnStructReceiver()
    {
        using var host = new ExistentialReturnRecoveryStructHost("value");
        AssertEqual("q/value/0", host.Describe("q"), "struct receiver string return built by Swift");
    }
}
