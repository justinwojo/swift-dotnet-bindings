// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Bug #5 regression coverage: protocols whose requirements are all `static var`
/// must skip the EveryProtocol conformance instead of emitting a `fatalError`
/// stub that fails Swift's type-checker. The fixture's protocol, conformer, and
/// consumer build only when the wrapper compiles cleanly — before the fix the
/// generated `extension EveryProtocol: Bug5StaticOnlyProtocol { ... }` block
/// rejected the conformance and the dylib never linked.
///
/// The proxy class for the protocol is intentionally suppressed via the existing
/// `EveryProtocolConformanceSkipped` propagation path. The protocol interface
/// itself is still emitted, so consumers can pass conformers around and call
/// instance methods that surface the static values.
/// </summary>
public class StaticOnlyProtocolSkipTests : TestBase
{
    public StaticOnlyProtocolSkipTests(TestResults results) : base(results) { }

    public void TestStaticIdentifierThroughInstanceWrapper()
    {
        using var conformer = new Bug5StaticOnlyConformer();
        AssertNotNull(conformer, "Static-only protocol conformer still constructs");

        using var consumer = new Bug5StaticOnlyConsumer();
        AssertEqual("static-only-default", consumer.GetIdentifier(), "Static-only protocol identifier via consumer");
        AssertEqual(7, consumer.GetRank(), "Static-only protocol rank via consumer");
    }

    public void TestProtocolProxyIsNotEmitted()
    {
        // The C# interface IBug5StaticOnlyProtocol must still be emitted (consumers
        // can hold typed references to existential values), but the *proxy* class
        // — which would need the witness table getter Swift refused to compile —
        // must be suppressed via the EveryProtocolConformanceSkipped path.
        var assembly = typeof(Bug5StaticOnlyConformer).Assembly;
        var proxyType = assembly.GetType("SwiftBindingsTestLib.SwiftInterop.Bug5StaticOnlyProtocolProxy");
        AssertNull(proxyType, "Bug #5: static-only requirements suppress the SwiftInterop proxy");
        AssertNull(assembly.GetType("SwiftBindingsTestLib.Bug5StaticOnlyProtocolProxy"),
            "Bug #5: static-only requirements suppress the proxy in the module namespace");
        TestLogger.Info("Bug5StaticOnlyProtocolProxy correctly absent from generated bindings");
    }
}
