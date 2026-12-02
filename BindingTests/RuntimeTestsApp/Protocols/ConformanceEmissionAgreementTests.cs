// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Linq;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// End-to-end gate for the conformance-keep ↔ member-emission AGREEMENT fix.
///
/// <para>The Swift fixture (<c>ConformanceEmissionAgreement.swift</c>) declares a plain
/// (non-PAT) protocol <c>AsyncTagProvider</c> with a sync <c>label()</c> and an
/// <c>async currentTag()</c> requirement, projecting to a clean
/// <c>IAsyncTagProvider</c> interface. <c>GenericTagValueBox&lt;Element&gt;</c> witnesses
/// <c>currentTag()</c> as an async method on an unspecialized generic STRUCT, which
/// the emitter cannot emit. Before the fix, the conformance-keep gate (the
/// lightweight <c>CanEmitMethod</c>) and the member-emission gate
/// (<c>ValidateMethodEmission</c>) disagreed: the binding declared the generic
/// conformer <c>: IAsyncTagProvider</c> with no <c>CurrentTagAsync</c> member, so the
/// WHOLE module failed to compile (CS0535).</para>
///
/// <para>What this proves, and where:
/// <list type="bullet">
///   <item>COMPILE time — the module builds at all. The mere presence of this file
///     (with <c>GenericTagValueBox</c> emitted) means the agreement gate dropped the
///     unsatisfiable conformance instead of emitting uncompilable C#.</item>
///   <item>RUNTIME — the fix is surgical: the NON-generic <c>ConcreteTagBox</c> keeps
///     the conformance and round-trips both witnesses, the generic CLASS
///     <c>GenericTagBox</c> keeps it too (the generic-parent async bridge binds its async
///     witness), while <c>GenericTagValueBox</c> degrades gracefully (keeps its emittable
///     <c>Label()</c>, loses only the <c>IAsyncTagProvider</c> projection).</item>
/// </list></para>
/// </summary>
public class ConformanceEmissionAgreementTests : TestBase
{
    public ConformanceEmissionAgreementTests(TestResults results) : base(results) { }

    #region Emittable conformer — conformance KEPT, both witnesses round-trip

    public void TestConcreteConformerSyncWitness()
    {
        using var concrete = new ConcreteTagBox("alpha", 3);
        AssertTrue(concrete.GetType().GetInterfaces().Any(i => i == typeof(IAsyncTagProvider)),
            "ConcreteTagBox keeps the IAsyncTagProvider projection");
        AssertEqual("alpha", concrete.GetLabel(), "ConcreteTagBox sync witness via the concrete wrapper");

        IAsyncTagProvider asInterface = concrete;
        AssertEqual("alpha", asInterface.GetLabel(), "ConcreteTagBox sync witness via IAsyncTagProvider");
    }

    public async Task TestConcreteConformerAsyncWitness()
    {
        var concrete = new ConcreteTagBox("beta", 42);
        var tag = await WithTimeout(concrete.GetCurrentTagAsync(), DefaultAsyncTimeout);
        AssertEqual(42, tag,
            "Async currentTag() witness round-trips on the emittable conformer");
        TestLogger.Info($"ConcreteTagBox.CurrentTagAsync() = {tag}");
    }

    #endregion

    #region Generic class conformer — async witness bridged, conformance KEPT

    public async Task TestGenericClassConformerKeepsConformance()
    {
        using var genericBox = Functions.MakeGenericTagBox(99);
        AssertTrue(genericBox.GetType().GetInterfaces().Any(i => i == typeof(IAsyncTagProvider)),
            "GenericTagBox keeps the IAsyncTagProvider projection once its async witness binds");
        AssertEqual("generic", genericBox.GetLabel(), "GenericTagBox sync witness");

        var tag = await WithTimeout(genericBox.GetCurrentTagAsync(), DefaultAsyncTimeout);
        AssertEqual(99, tag, "GenericTagBox async witness round-trips through the generic-parent bridge");

        IAsyncTagProvider asInterface = genericBox;
#pragma warning disable SB0003 // a concrete conformer: the interface call reaches its own implementation; SB0003 concerns Swift-vended values
        var viaInterface = await WithTimeout(asInterface.GetCurrentTagAsync(), DefaultAsyncTimeout);
#pragma warning restore SB0003
        AssertEqual(99, viaInterface, "GenericTagBox async witness via IAsyncTagProvider");
    }

    #endregion

    #region Generic struct conformer — conformance DROPPED, type degrades gracefully

    public void TestGenericStructConformerDropsConformance()
    {
        using var valueBox = Functions.MakeGenericTagValueBox(7);
        AssertFalse(valueBox.GetType().GetInterfaces().Any(i => i == typeof(IAsyncTagProvider)),
            "GenericTagValueBox drops the unemittable async conformance");
        AssertEqual("generic value", valueBox.GetLabel(), "GenericTagValueBox keeps its concrete sync witness");
    }

    #endregion
}
