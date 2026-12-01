// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Patterns;

public class StaticFactoryTests : TestBase
{
    public StaticFactoryTests(TestResults results) : base(results) { }

    public void TestCreateWithValidNameVersion()
    {
        using var loader = ConfigLoader.Create("AppConfig");
        AssertNotNull(loader, "Name-only factory accepts AppConfig");
        AssertEqual("AppConfig", loader!.Name, "Name-only factory preserves name");
        AssertEqual(1, loader.Version, "Name-only factory uses default version");

        var description = loader.GetDescribe();
        AssertEqual("AppConfig v1", description, "Description from name-only factory result");
    }

    public void TestCreateWithEmptyNameReturnsNull()
    {
        using var emptyName = ConfigLoader.Create("");
        AssertNull(emptyName, "Name-only factory rejects empty name");
        using var negativeVersion = ConfigLoader.Create("Config", -1);
        AssertNull(negativeVersion, "Name-and-version factory rejects negative version");
        using var zeroVersion = ConfigLoader.Create("Config", 0);
        AssertNull(zeroVersion, "Name-and-version factory rejects zero version");
    }

    public void TestCreateWithNameAndVersion()
    {
        using var loader = ConfigLoader.Create("VersionedConfig", 2);
        AssertNotNull(loader, "Name-and-version factory accepts version 2");
        AssertEqual("VersionedConfig", loader!.Name, "Name-and-version factory preserves name");
        AssertEqual(2, loader.Version, "Name-and-version factory preserves version 2");
    }
}
