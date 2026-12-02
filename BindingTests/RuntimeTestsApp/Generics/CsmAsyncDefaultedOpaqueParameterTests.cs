// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// An async method whose defaulted <c>some P</c> parameter is specialized once per conformer must
/// bind one overload per conformer, each passing the conformer it names, plus the form that leaves
/// the parameter to its Swift default. The Swift side returns the style's tag times 1000 plus the
/// prefix, so each call proves which conformer arrived.
/// </summary>
public class CsmAsyncDefaultedOpaqueParameterTests : TestBase
{
    public CsmAsyncDefaultedOpaqueParameterTests(TestResults results) : base(results) { }

    public async Task TestEachConformerBindsItsOwnSpecialization()
    {
        using var sink = new CsmAsyncDumpSink();

        using (var tagged = new CsmAsyncTaggedStyle(7))
        {
            AssertEqual(7005, await WithTimeout(sink.DumpAsync(5, tagged), DefaultAsyncTimeout),
                "the tagged style must reach Swift as the style argument");
        }

        using (var plain = new CsmAsyncPlainStyle())
        {
            AssertEqual(1005, await WithTimeout(sink.DumpAsync(5, plain), DefaultAsyncTimeout),
                "the plain style must reach Swift as the style argument");
        }
    }

    public async Task TestOmittingTheStyleUsesTheSwiftDefault()
    {
        using var sink = new CsmAsyncDumpSink();
        AssertEqual(1005, await WithTimeout(sink.DumpAsync(5), DefaultAsyncTimeout),
            "leaving the style out must let Swift fill its default, the plain style");
    }
}
