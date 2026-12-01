// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// A C# delegate that omits requirements Swift gives a protocol-extension default. Before the fix
/// the Swift witness called every C# slot unconditionally; an omitted requirement reached the
/// interface's default body, which throws, and the process failed fast on the first callback Swift
/// treats as optional. Now Swift asks the proxy first and runs its own default for a member the
/// implementation omits, exactly as it does for a Swift conformer — including a default that calls
/// another requirement the C# type DOES implement.
/// </summary>
public class ReverseDispatchExtensionDefaultTests : TestBase
{
    public ReverseDispatchExtensionDefaultTests(TestResults results) : base(results) { }

    private sealed class StartOnlyDelegate : IDefaultedCallbackDelegate
    {
        public readonly List<int> Started = new();
        public void DidBeginDefaultedRun(int tag) => Started.Add(tag);
    }

    private sealed class ScaleDelegate : IDefaultedCallbackDelegate
    {
        public void DidBeginDefaultedRun(int tag) { }
        public int GetDefaultedRunScale() => 2;
    }

    private sealed class FullDelegate : IDefaultedCallbackDelegate
    {
        public readonly List<int> Progress = new();
        public int DefaultedRunPriority => 42;
        public void DidBeginDefaultedRun(int tag) { }
        public void DefaultedRunDidProgress(int value) => Progress.Add(value);
        public bool DefaultedRunShouldContinue(int value) => false;
        public string DefaultedRunLabel(int value) => $"cs-{value}";
        public int GetDefaultedRunScale() => 1000;
    }

    private sealed class ExplicitPriorityDelegate : IDefaultedCallbackDelegate
    {
        public void DidBeginDefaultedRun(int tag) { }
        int IDefaultedCallbackDelegate.DefaultedRunPriority => 99;
    }

    private class BaseContinueDelegate : IDefaultedCallbackDelegate
    {
        public void DidBeginDefaultedRun(int tag) { }
        public virtual bool DefaultedRunShouldContinue(int value) => false;
    }

    private sealed class DerivedContinueDelegate : BaseContinueDelegate
    {
    }

    private static string RunWith(IDefaultedCallbackDelegate implementation, int value)
    {
        DefaultedCallbackLog.GetDrain();
        var host = new DefaultedCallbackHost();
        host.Delegate = implementation;
        return host.Run(value);
    }

    public void TestOmittedRequirementsRunSwiftDefaults()
    {
        var expected = Functions.RunDefaultedCallbackOracle(3);
        AssertEqual("true|default-30|7", expected, "Swift conformer relying on every default");

        var implementation = new StartOnlyDelegate();
        var result = RunWith(implementation, 3);

        AssertEqual(expected, result, "C# delegate omitting every defaulted requirement matches the Swift conformer");
        AssertEqual("default-progress:3", DefaultedCallbackLog.GetDrain(), "Swift's void default ran");
        AssertEqual(1, implementation.Started.Count, "the required callback reached C#");
        AssertEqual(3, implementation.Started[0], "the required callback received its argument");
    }

    public void TestSwiftDefaultReachesImplementedRequirement()
    {
        // label(for:)'s Swift default calls scale(), which the C# type implements.
        var result = RunWith(new ScaleDelegate(), 3);

        AssertEqual("true|default-6|7", result, "Swift's label default used the C# scale");
        AssertEqual("default-progress:3", DefaultedCallbackLog.GetDrain(), "Swift's void default ran");
    }

    public void TestImplementedRequirementsCallCSharp()
    {
        var implementation = new FullDelegate();
        var result = RunWith(implementation, 3);

        AssertEqual("false|cs-3|42", result, "every implemented requirement answered from C#");
        AssertEqual("", DefaultedCallbackLog.GetDrain(), "no Swift default ran");
        AssertEqual(1, implementation.Progress.Count, "the implemented void callback reached C#");
    }

    public void TestExplicitInterfaceImplementationIsImplemented()
    {
        var result = RunWith(new ExplicitPriorityDelegate(), 2);

        AssertEqual("true|default-20|99", result, "the explicitly implemented property answered from C#");
    }

    public void TestInheritedImplementationIsImplemented()
    {
        var result = RunWith(new DerivedContinueDelegate(), 4);

        AssertEqual("false|default-40|7", result, "the base class's implementation answered from C#");
    }

    public void TestSwiftConformerStillUsesItsOwnDefaults()
    {
        DefaultedCallbackLog.GetDrain();
        var host = new DefaultedCallbackHost();
        host.Delegate = new SwiftDefaultedCallbackDelegate();

        AssertEqual("true|default-50|7", host.Run(5), "Swift conformer through the C# property");
        AssertEqual("swift-start:5;default-progress:5", DefaultedCallbackLog.GetDrain(), "Swift conformer's log");
    }

    // ── NSObjectProtocol-rooted delegate ──────────────────────────────────────────────────────

    private sealed class SessionEndOnly : IDefaultedSessionDelegate
    {
        public readonly List<int> Ended = new();
        public void DefaultedSessionDidEnd(int code) => Ended.Add(code);
    }

    private sealed class SessionRetry : IDefaultedSessionDelegate
    {
        public void DefaultedSessionDidEnd(int code) { }
        public int DefaultedSessionShouldRetry(int attempt) => -attempt;
    }

    public void TestObjectRootedDelegateOmittingDefaultsRunsSwiftDefaults()
    {
        DefaultedCallbackLog.GetDrain();
        var implementation = new SessionEndOnly();
        var host = new DefaultedSessionHost();
        host.Delegate = implementation;

        AssertEqual(105, host.Drive(5), "Swift's retry default");
        AssertEqual("default-session-update:5", DefaultedCallbackLog.GetDrain(), "Swift's void default ran");
        AssertEqual(1, implementation.Ended.Count, "the required callback reached C#");
        GC.KeepAlive(implementation);
    }

    public void TestObjectRootedDelegateImplementedRequirementCallsCSharp()
    {
        DefaultedCallbackLog.GetDrain();
        var implementation = new SessionRetry();
        var host = new DefaultedSessionHost();
        host.Delegate = implementation;

        AssertEqual(-6, host.Drive(6), "the implemented requirement answered from C#");
        GC.KeepAlive(implementation);
    }

    // ── Global-actor-isolated delegate ────────────────────────────────────────────────────────

    private sealed class FinishOnly : IMainActorDefaultedDelegate
    {
        public int Finished = -1;
        public void MainActorDefaultedDidFinish(int code) => Finished = code;
    }

    private sealed class FinishAndScale : IMainActorDefaultedDelegate
    {
        public void MainActorDefaultedDidFinish(int code) { }
        public int GetMainActorDefaultedScale() => 10;
    }

    public void TestMainActorDelegateOmittingDefaultRunsSwiftDefault()
    {
        var implementation = new FinishOnly();
        var host = new MainActorDefaultedHost();
        host.Delegate = implementation;

        AssertEqual(12, host.Finish(3), "Swift's scale default");
        AssertEqual(3, implementation.Finished, "the required callback reached C#");
    }

    public void TestMainActorDelegateImplementedRequirementCallsCSharp()
    {
        var host = new MainActorDefaultedHost();
        host.Delegate = new FinishAndScale();

        AssertEqual(30, host.Finish(3), "the implemented requirement answered from C#");
    }

    // ── A protocol whose Swift defaults a C# implementation cannot reach ───────────────────────

    private sealed class UnreachableComplete : IUnreachableDefaultDelegate
    {
        public int this[int unreachableSlot] => unreachableSlot * 100;
        public int UnreachableRequired(int value) => value + 1;
        public int UnreachableComputed(int value) => value * 7;
    }

    private sealed class UnreachableOmitsValue : IUnreachableDefaultDelegate
    {
        public int this[int unreachableSlot] => 0;
        public int UnreachableRequired(int value) => value;
    }

    public void TestUnreachableVoidDefaultIsANoOp()
    {
        DefaultedCallbackLog.GetDrain();
        var host = new UnreachableDefaultHost();
        host.Delegate = new UnreachableComplete();

        AssertEqual(203, host.NotifyAndRequire(2), "required + subscript answered from C#");
        AssertEqual("", DefaultedCallbackLog.GetDrain(), "the omitted void callback did nothing");
        AssertEqual(21, host.Compute(3), "the implemented value requirement answered from C#");
    }

    public void TestUnreachableValueDefaultIsRefusedWhenWrapped()
    {
        var host = new UnreachableDefaultHost();

        AssertThrows<NotSupportedException>(() => host.Delegate = new UnreachableOmitsValue(),
            "an implementation omitting a value requirement with an unreachable default is refused before Swift holds it");
        AssertEqual(-1, host.Compute(3), "Swift never received the refused delegate");
    }
}
