// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.ObjCInterop;

/// <summary>
/// Reads strings both through an optional NSObject-derived property accessor and
/// through distinct optional native method returns. The original getter corruption
/// changed an inline byte on each read, so the repeated reads must stay stable.
/// </summary>
public class OptionalObjCClassPropertyTests : TestBase
{
    public OptionalObjCClassPropertyTests(TestResults results) : base(results) { }

    public void TestOptionalObjCClassPropertyNoCumulativeDrift()
    {
        // The original corruption was cumulative: each Optional-getter call retained the
        // returned object and bumped its inline small-string storage, so the same name read
        // worse on each iteration. Reading the getter many times must keep the value stable.
        using var client = new ClientCarrier();
        AssertNull(client.Info, "ClientCarrier.Info before set: nil");

        using var info = new InfoCarrier("TestApp", null, "2.0", null);
        client.Info = info;

        for (int i = 0; i < 8; i++)
        {
            var readBack = client.Info;
            AssertNotNull(readBack, $"ClientCarrier.Info should be Some (iteration {i})");
            AssertEqual("TestApp", readBack!.Name.ToString(),
                $"InfoCarrier.Name stable with no cumulative drift (iteration {i})");
        }
    }

    public void TestOptionalObjCClassPropertyVariousSmallStrings()
    {
        // Small (SSO) strings store their bytes inline in the object's field, the exact
        // memory the corruption mutated. Exercise several so a single lucky value can't pass.
        string[] names = { "TestApp", "ABCDEFG", "abcde", "X", "Hello World" };
        foreach (var expected in names)
        {
            using var client = new ClientCarrier();
            using var info = new InfoCarrier(expected, null, null, null);
            client.Info = info;

            var readBack = client.Info;
            AssertNotNull(readBack, $"Info Some for \"{expected}\"");
            AssertEqual(expected, readBack!.Name.ToString(),
                $"InfoCarrier.Name round-trips for \"{expected}\"");
        }
    }

    public void TestOptionalObjCClassPropertyOptionalStringFields()
    {
        using var client = new ClientCarrier();
        using var info = new InfoCarrier("PartnerApp", "partner-123", "9.9", "https://example.com");
        client.Info = info;

        var readBack = client.Info;
        AssertNotNull(readBack, "ClientCarrier.Info should be Some");
        AssertEqual("PartnerApp", readBack!.Name.ToString(), "Name round-trips");
        AssertEqual("partner-123", readBack.PartnerId, "PartnerId round-trips");
        AssertEqual("9.9", readBack.Version, "Version round-trips");
        AssertEqual("https://example.com", readBack.Url, "Url round-trips");
    }

    public void TestSnapshotInfoReturnNoCumulativeDrift()
    {
        using var client = new ClientCarrier();
        AssertNull(client.GetSnapshotInfo(), "GetSnapshotInfo before set: nil");
        using var info = new InfoCarrier("TestApp", "partner-123", "9.9", "https://example.com");
        client.Info = info;

        for (int i = 0; i < 8; i++)
        {
            // The accessor can return the same managed peer; its owner is the using above.
            var returned = client.GetSnapshotInfo();
            AssertNotNull(returned, $"GetSnapshotInfo after set, read {i}: non-nil");
            AssertEqual("TestApp", returned!.Name.ToString(), $"GetSnapshotInfo after set, read {i}: name");
            AssertEqual("partner-123", returned.PartnerId, $"GetSnapshotInfo after set, read {i}: partner ID");
            AssertEqual("9.9", returned.Version, $"GetSnapshotInfo after set, read {i}: version");
            AssertEqual("https://example.com", returned.Url, $"GetSnapshotInfo after set, read {i}: URL");
        }
    }

    public void TestMakeInfoCarrierReturnVariousStrings()
    {
        // Swift-origin strings (built entirely Swift-side) returned through the Optional method
        // path. Includes one heap-backed name (>15 UTF-8 bytes, past Swift's small-string inline
        // limit) so the fix is shown to preserve both inline and out-of-line String storage.
        string[] names = { "TestApp", "ABCDEFG", "X", "this-is-a-long-application-name-well-over-fifteen-bytes" };
        foreach (var expected in names)
        {
            using var readBack = TestLibFunctions.MakeInfoCarrier(expected, null, null, null);
            AssertNotNull(readBack, $"MakeInfoCarrier Some for \"{expected}\"");
            AssertEqual(expected, readBack!.Name.ToString(),
                $"Swift-origin Name round-trips through the Optional method return for \"{expected}\"");
        }

        AssertNull(TestLibFunctions.MakeNilInfoCarrier(), "MakeNilInfoCarrier: nil method return");
    }
}
