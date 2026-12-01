// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;
using SwiftBindingsTestLib.SwiftInterop;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Proxy-receiver coverage for an <c>Optional&lt;ClosedRange&lt;Float&gt;&gt;</c> protocol getter.
/// A C# type implements <see cref="IRangeBoundsProvider"/>; Swift reads its <c>AllowedRange</c>
/// through the generated proxy receiver, marshalling the C# <c>SwiftClosedRange&lt;float&gt;?</c>
/// into <c>SwiftOptional&lt;SwiftClosedRange&lt;float&gt;&gt;</c>. ClosedRange is handle-backed (no
/// nested <c>.Buffer</c>), so both the receiver getter conversion and its sizing carrier must name
/// the wrapper — the path that was latently emitting a nonexistent <c>.Buffer</c>.
/// </summary>
public class OptionalClosedRangeProviderTests : TestBase
{
    public OptionalClosedRangeProviderTests(TestResults results) : base(results) { }

    public void TestProviderRangeSpanSome()
    {
        using (var range = new SwiftClosedRange<float>(2.0f, 7.5f))
        {
            var provider = new TestRangeProvider(range);
            AssertEqual(5.5f, TestLibFunctions.ReadProviderRangeSpan(provider),
                "Some(2...7.5): Swift subtracts the two ClosedRange endpoints");
        }

        var none = new TestRangeProvider(null);
        AssertEqual(-1f, TestLibFunctions.ReadProviderRangeSpan(none), "None: Swift returns the nil range sentinel");
        AssertTrue(TestLibFunctions.ProviderRangeIsNil(none), "None: the proxy packs a nil optional");

        using var zero = new SwiftClosedRange<float>(0.0f, 0.0f);
        var someZero = new TestRangeProvider(zero);
        AssertFalse(TestLibFunctions.ProviderRangeIsNil(someZero), "Some(0...0): a zero payload still has the Some tag");
    }

}

/// <summary>
/// C# conformer to <see cref="IRangeBoundsProvider"/> that vends a fixed optional range from its
/// <c>AllowedRange</c> getter — the value Swift reads back through the proxy receiver.
/// </summary>
internal sealed class TestRangeProvider : IRangeBoundsProvider
{
    private readonly SwiftClosedRange<float>? _range;

    public TestRangeProvider(SwiftClosedRange<float>? range) => _range = range;

    public SwiftClosedRange<float>? AllowedRange => _range;
}
