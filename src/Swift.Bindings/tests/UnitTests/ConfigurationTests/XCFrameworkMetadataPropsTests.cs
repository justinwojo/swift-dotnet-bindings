// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Xml;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests
{
    #region E. Metadata Props Emission Tests

    public class MetadataPropsEmissionTests
    {
        private static readonly Microsoft.Extensions.Logging.ILogger _logger = NullLogger.Instance;

        [Fact]
        public void EmitMetadataProps_ContainsAllProperties()
        {
            var dir = CreateTempDir();
            try
            {
                var metadata = CreateTestMetadata();
                XCFrameworkMetadataExtractor.EmitMetadataProps(
                    metadata, dir, true, "ImagePipelineSwiftBindings", 2, _logger);

                var doc = new XmlDocument();
                doc.Load(Path.Combine(dir, "binding-metadata.props"));

                var root = doc.DocumentElement!;
                Assert.Equal("Project", root.Name);
                Assert.NotNull(root.SelectSingleNode("PropertyGroup"));

                AssertPropertyValue(root, "_SwiftBindingPackageVersion", "12.8.0");
                AssertPropertyValue(root, "_SwiftBindingMinimumOSVersion", "15.0");
                AssertPropertyValue(root, "_SwiftBindingModuleName", "ImagePipeline");
                AssertPropertyValue(root, "_SwiftBindingIsVersionPlaceholder", "False");
                AssertPropertyValue(root, "_SwiftBindingHasWrapperXCFramework", "True");
                AssertPropertyValue(root, "_SwiftBindingWrapperModuleName", "ImagePipelineSwiftBindings");
                AssertPropertyValue(root, "_SwiftBindingWrapperSliceCount", "2");
                AssertPropertyValue(root, "_SwiftBindingSourceNativeLinkage", "Dynamic");
                Assert.Null(root.SelectSingleNode("PropertyGroup/_SwiftBindingDependencies"));
                Assert.Null(root.SelectSingleNode("PropertyGroup/_SwiftBindingHasBridgeSwift"));
                Assert.Null(root.SelectSingleNode("PropertyGroup/_SwiftBindingBridgeModuleName"));
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void EmitMetadataProps_StaticSourceNativeLinkage_EmitsStatic()
        {
            // Gap 2: a static-archive source emits Static so the SDK drops the source
            // xcframework reference (the wrapper is the sole carrier).
            var dir = CreateTempDir();
            try
            {
                XCFrameworkMetadataExtractor.EmitMetadataProps(
                    CreateTestMetadata(), dir, true, "ImagePipelineSwiftBindings", 2, _logger,
                    sourceNativeLinkage: NativeLinkage.Static);

                var doc = new XmlDocument();
                doc.Load(Path.Combine(dir, "binding-metadata.props"));
                AssertPropertyValue(doc.DocumentElement!, "_SwiftBindingSourceNativeLinkage", "Static");
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void EmitMetadataProps_NoWrapper_ReflectsState()
        {
            var dir = CreateTempDir();
            try
            {
                var metadata = new XCFrameworkMetadata
                {
                    LibraryVersion = "1.0",
                    PackageVersion = "0.0.0",
                    IsVersionPlaceholder = true,
                    MinimumOSVersion = "15.0",
                    EffectiveMinimumOSVersion = "15.0",
                    SdkVersion = null,
                    ModuleName = "TestLib",
                    Platforms = new List<string>()
                };

                XCFrameworkMetadataExtractor.EmitMetadataProps(
                    metadata, dir, false, "TestLibSwiftBindings", 0, _logger);

                var doc = new XmlDocument();
                doc.Load(Path.Combine(dir, "binding-metadata.props"));
                var root = doc.DocumentElement!;

                AssertPropertyValue(root, "_SwiftBindingPackageVersion", "0.0.0");
                AssertPropertyValue(root, "_SwiftBindingIsVersionPlaceholder", "True");
                AssertPropertyValue(root, "_SwiftBindingHasWrapperXCFramework", "False");
                AssertPropertyValue(root, "_SwiftBindingWrapperSliceCount", "0");
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void EmitMetadataProps_SerializesSwiftDependencyFieldsAndEscapesPaths()
        {
            var dir = CreateTempDir();
            try
            {
                var dependencies = new List<FrameworkDependencyInfo>
                {
                    new()
                    {
                        XCFrameworkPath = "/test/R&D/Libs<2>/Primary.xcframework",
                        ModuleName = "Primary",
                        PackageVersion = "2.3.4",
                    },
                    new()
                    {
                        XCFrameworkPath = "/test/path;with|delimiters/100%done/Secondary.xcframework",
                        ModuleName = "Secondary",
                        PackageId = "Custom.Secondary",
                    },
                    new() { XCFrameworkPath = "/test/ObjCOnly.xcframework", ModuleName = "ObjCOnly", IsObjCOnly = true },
                };

                XCFrameworkMetadataExtractor.EmitMetadataProps(
                    CreateTestMetadata(), dir, true, "ImagePipelineSwiftBindings", 2, _logger, dependencies);

                var doc = new XmlDocument();
                doc.Load(Path.Combine(dir, "binding-metadata.props"));
                var dependencyProperty = doc.DocumentElement!.SelectSingleNode("PropertyGroup/_SwiftBindingDependencies");
                Assert.NotNull(dependencyProperty);
                var entries = dependencyProperty!.InnerText.Split(';');
                Assert.Collection(entries,
                    entry => Assert.Equal(
                        new[] { "Primary", "Primary.Swift.iOS", "2.3.4", "/test/R&D/Libs<2>/Primary.xcframework" },
                        entry.Split('|')),
                    entry => Assert.Equal(
                        new[] { "Secondary", "Custom.Secondary", "0.0.0",
                            "/test/path%3Bwith%7Cdelimiters/100%25done/Secondary.xcframework" },
                        entry.Split('|')));
            }
            finally { Directory.Delete(dir, true); }
        }

        private static void AssertPropertyValue(XmlElement root, string propertyName, string expectedValue)
        {
            var node = root.SelectSingleNode($"//PropertyGroup/{propertyName}");
            Assert.NotNull(node);
            Assert.Equal(expectedValue, node!.InnerText);
        }

        private static XCFrameworkMetadata CreateTestMetadata() => new()
        {
            LibraryVersion = "12.8.0",
            PackageVersion = "12.8.0",
            IsVersionPlaceholder = false,
            MinimumOSVersion = "13.0",
            EffectiveMinimumOSVersion = "15.0",
            SdkVersion = "18.0",
            ModuleName = "ImagePipeline",
            Platforms = new List<string> { "ios-simulator", "ios" }
        };

        private static string CreateTempDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), $"meta_props_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    #endregion

    #region F. Bridge Metadata Props Tests

    public class BridgeMetadataPropsTests
    {
        private static readonly Microsoft.Extensions.Logging.ILogger _logger = NullLogger.Instance;

        [Fact]
        public void EmitAndUpdateMetadataPropsBridgeStatus_TracksBridgeArtifacts()
        {
            var dir = CreateTempDir();
            try
            {
                var metadata = CreateTestMetadata();
                XCFrameworkMetadataExtractor.EmitMetadataProps(
                    metadata, dir, true, "ImagePipelineSwiftBindings", 2, _logger,
                    hasBridgeSwift: true, bridgeModuleName: "ExplicitTestBridge");

                var doc = new XmlDocument();
                doc.Load(Path.Combine(dir, "binding-metadata.props"));
                var root = doc.DocumentElement!;

                AssertPropertyValue(root, "_SwiftBindingHasBridgeSwift", "True");
                AssertPropertyValue(root, "_SwiftBindingBridgeModuleName", "ExplicitTestBridge");
                AssertPropertyValue(root, "_SwiftBindingHasBridgeXCFramework", "False");
                AssertPropertyValue(root, "_SwiftBindingBridgeSliceCount", "0");

                XCFrameworkMetadataExtractor.UpdateMetadataPropsBridgeStatus(
                    dir, true, "ExplicitTestBridge", 2, _logger);

                doc.Load(Path.Combine(dir, "binding-metadata.props"));
                AssertPropertyValue(doc.DocumentElement!, "_SwiftBindingHasBridgeXCFramework", "True");
                AssertPropertyValue(doc.DocumentElement!, "_SwiftBindingBridgeSliceCount", "2");
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void EmitMetadataProps_WithBridge_DefaultModuleName()
        {
            var dir = CreateTempDir();
            try
            {
                var metadata = CreateTestMetadata();
                XCFrameworkMetadataExtractor.EmitMetadataProps(
                    metadata, dir, true, "ImagePipelineSwiftBindings", 2, _logger,
                    hasBridgeSwift: true);

                var doc = new XmlDocument();
                doc.Load(Path.Combine(dir, "binding-metadata.props"));
                var root = doc.DocumentElement!;

                // Default bridge module name: {ModuleName}Bridge
                AssertPropertyValue(root, "_SwiftBindingBridgeModuleName", "ImagePipelineBridge");
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void UpdateMetadataPropsBridgeStatus_NoFile_DoesNotThrow()
        {
            var dir = CreateTempDir();
            try
            {
                // Should log warning but not throw
                XCFrameworkMetadataExtractor.UpdateMetadataPropsBridgeStatus(
                    dir, true, "ImagePipelineBridge", 2, _logger);
            }
            finally { Directory.Delete(dir, true); }
        }

        private static void AssertPropertyValue(XmlElement root, string propertyName, string expectedValue)
        {
            var node = root.SelectSingleNode($"//PropertyGroup/{propertyName}");
            Assert.NotNull(node);
            Assert.Equal(expectedValue, node!.InnerText);
        }

        private static XCFrameworkMetadata CreateTestMetadata() => new()
        {
            LibraryVersion = "12.8.0",
            PackageVersion = "12.8.0",
            IsVersionPlaceholder = false,
            MinimumOSVersion = "13.0",
            EffectiveMinimumOSVersion = "15.0",
            SdkVersion = "18.0",
            ModuleName = "ImagePipeline",
            Platforms = new List<string> { "ios-simulator", "ios" }
        };

        private static string CreateTempDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), $"bridge_props_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    #endregion
}
