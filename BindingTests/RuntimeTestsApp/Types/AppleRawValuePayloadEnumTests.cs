// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Types;

/// <summary>
/// Swift enums whose case payload is an Apple framework enum with a declared raw type — an
/// <c>Int32</c>-backed <c>CLAuthorizationStatus</c> and an <c>Int</c>-backed
/// <c>UIBarButtonItem.SystemItem</c>. The payload's width comes from that raw type, so a wrong width
/// shows up as a Swift-side <c>rawValue</c> that disagrees with the value C# put in or read out.
/// </summary>
public class AppleRawValuePayloadEnumTests : TestBase
{
    public AppleRawValuePayloadEnumTests(TestResults results) : base(results) { }

    public void TestInt32BackedPayloadRoundTripsThroughSwift()
    {
        using var constructed = LocationPermissionEvent.Changed(CoreLocation.CLAuthorizationStatus.Denied);
        AssertEqual((int)CoreLocation.CLAuthorizationStatus.Denied, constructed.RawStatus,
            "Changed(Denied): Swift reads the raw value C# placed in the payload");

        foreach (var rawStatus in new[] { (int)CoreLocation.CLAuthorizationStatus.AuthorizedAlways, 99 })
        {
            using var made = LocationPermissionEvent.Make(rawStatus);
            AssertEqual(LocationPermissionEvent.CaseTag.Changed, made.Tag, $"Make({rawStatus}): selects Changed");
            AssertEqual(rawStatus, made.RawStatus, $"Make({rawStatus}): Swift reads the full Int32 raw value");
            AssertTrue(made.TryGetChanged(out var status), $"Make({rawStatus}): reads the Changed payload");
            AssertEqual(rawStatus, (int)status, $"Make({rawStatus}): C# reads the raw value Swift stored");
        }

        using var unknown = LocationPermissionEvent.Make(-1);
        AssertEqual(LocationPermissionEvent.CaseTag.Unknown, unknown.Tag, "Make(-1): selects the payloadless case");
        AssertEqual(-1, unknown.RawStatus, "Make(-1): the payloadless case reports no raw value");
    }

    public void TestIntBackedPayloadRoundTripsThroughSwift()
    {
        using var constructed = BarItemEvent.Tapped(UIKit.UIBarButtonSystemItem.Add);
        AssertEqual((int)UIKit.UIBarButtonSystemItem.Add, constructed.RawItem,
            "Swift reads the raw value C# placed in the payload");

        using var made = BarItemEvent.Tapping((int)UIKit.UIBarButtonSystemItem.Cancel);
        AssertEqual(BarItemEvent.CaseTag.Tapped, made.Tag, "a valid raw item builds the payload case");
        AssertTrue(made.TryGetTapped(out var item), "the payload can be read back");
        AssertEqual(UIKit.UIBarButtonSystemItem.Cancel, item, "C# reads the payload Swift stored");
    }
}
