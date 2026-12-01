// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Xml.Linq;
using BindingsGeneration.ObjC;
using Xunit;
using static BindingsGeneration.Tests.ObjCTests.ObjCTestHelpers;

namespace BindingsGeneration.Tests.ObjCTests;

public class ObjCMetadataPropsEmitterTests
{

    [Theory]
    [InlineData("ObjC", "MyModule")]
    [InlineData("Mixed", "MixedModule")]
    public void EmitsModuleAndFrameworkTypeWithoutWrapper(string frameworkType, string module)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"props_test_{Guid.NewGuid():N}");
        try
        {
            var xcfwPath = CreateMinimalXcframework(dir, module);
            ObjCMetadataPropsEmitter.Emit(dir, module, xcfwPath, frameworkType, Logger);

            var properties = XDocument.Load(Path.Combine(dir, "binding-metadata.props"));
            Assert.Equal(frameworkType, Assert.Single(properties.Descendants("_SwiftBindingFrameworkType")).Value);
            Assert.Equal(module, Assert.Single(properties.Descendants("_SwiftBindingModuleName")).Value);
            Assert.Equal("False", Assert.Single(properties.Descendants("_SwiftBindingHasWrapperXCFramework")).Value);
            Assert.Equal("0", Assert.Single(properties.Descendants("_SwiftBindingWrapperSliceCount")).Value);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    private static string CreateMinimalXcframework(string parentDir, string moduleName)
    {
        var xcfwPath = Path.Combine(parentDir, $"{moduleName}.xcframework");
        Directory.CreateDirectory(xcfwPath);
        // Minimal Info.plist so ExtractFromFrameworkPath doesn't crash
        File.WriteAllText(Path.Combine(xcfwPath, "Info.plist"), """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>AvailableLibraries</key>
                <array>
                    <dict>
                        <key>BinaryPath</key><string>lib.framework/lib</string>
                        <key>LibraryIdentifier</key><string>ios-arm64</string>
                        <key>LibraryPath</key><string>lib.framework</string>
                        <key>SupportedArchitectures</key><array><string>arm64</string></array>
                        <key>SupportedPlatform</key><string>ios</string>
                    </dict>
                </array>
            </dict>
            </plist>
            """);
        return xcfwPath;
    }
}
