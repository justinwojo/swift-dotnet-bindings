// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Pairs with <c>BindingTests/Sources/SwiftBindingsTestLib/Generics/OpaqueCollectionOverloadAvailability.swift</c>.
/// Two overloads above the deployment target take opaque collections; the one over
/// <c>some Collection&lt;some OpaqueElement&gt;</c> found no availability record, so its concrete
/// specialization was called with no <c>@available</c> and withdrawn when the wrapper failed to
/// compile. Its floor now comes from the ABI descriptor.
/// </summary>
public class OpaqueCollectionOverloadAvailabilityTests : TestBase
{
    public OpaqueCollectionOverloadAvailabilityTests(TestResults results) : base(results) { }

    public void TestOpaqueCollectionOverload_StringSpecialization()
    {
        if (!(OperatingSystem.IsIOSVersionAtLeast(16) || OperatingSystem.IsMacOSVersionAtLeast(13)
            || OperatingSystem.IsTvOSVersionAtLeast(16)))
        {
            TestLogger.Info("OpaqueOverloadStore.list requires iOS 16, macOS 13 or tvOS 16; skipping on this OS.");
            return;
        }

        using var items = new Swift.SwiftArray<Swift.SwiftString>();
        items.Append(new Swift.SwiftString("a"));
        items.Append(new Swift.SwiftString("b"));
        items.Append(new Swift.SwiftString("c"));

        AssertEqual("some:3", OpaqueOverloadStore.ListString(items),
            "the some-Collection-of-some overload ran on the String specialization");
    }
}
