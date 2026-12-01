// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Regression coverage: when a protocol declares a `__`-prefixed
/// requirement that DOES survive into the ABI JSON, the gate that skips
/// EveryProtocol conformance for digester-stripped requirements must NOT fire.
/// The proxy class, the C# interface, and the EveryProtocol witness for the
/// `__`-prefixed member must all emit normally.
///
/// The complementary digester-stripped shape (where `abi.json` lacks the
/// requirement) is exercised by `RealityFoundation.MaterialFunction` in
/// `nuke validate`: there the gate fires and the proxy is suppressed. Together
/// these two cover the gate from both sides.
/// </summary>
public class HiddenRequirementProtocolSkipTests : TestBase
{
    public HiddenRequirementProtocolSkipTests(TestResults results) : base(results) { }

    public void TestUnderscoredRequirementReachableThroughInterface()
    {
        using var consumer = new Bug17HiddenRequirementConsumer();
        AssertEqual("hidden-required", consumer.GetLabel(), "Hidden requirement consumer resolves the public label");

        using var conformer = new Bug17HiddenRequirementConformer();
        IBug17HiddenRequirementProtocol proto = conformer;
        AssertTrue(proto.__linkSPI, "ABI-retained __linkSPI getter dispatches through the interface");
    }

    public void TestProtocolProxyIsEmitted()
    {
        // The gate must NOT fire here: the ABI carries `__linkSPI`, so the
        // proxy can be witnessed normally. (The MaterialFunction case where the
        // proxy IS suppressed is covered by `nuke validate` against the
        // RealityFoundation framework.) The proxy is rooted in TrimmerRoots.xml
        // so this reflection lookup also returns non-null on NativeAOT — see
        // the comment there for why we don't use `[DynamicDependency]` or a
        // body-level `typeof(Proxy)` to keep the proxy alive.
        var assembly = typeof(Bug17HiddenRequirementConformer).Assembly;
        var proxyType = assembly.GetType("SwiftBindingsTestLib.SwiftInterop.Bug17HiddenRequirementProtocolProxy");
        AssertNotNull(proxyType,
            "Bug17HiddenRequirementProtocolProxy MUST be emitted — when the __-prefixed requirement is present in the ABI, the gate must not suppress the proxy");
        TestLogger.Info("Bug17HiddenRequirementProtocolProxy correctly present in generated bindings");
    }
}
