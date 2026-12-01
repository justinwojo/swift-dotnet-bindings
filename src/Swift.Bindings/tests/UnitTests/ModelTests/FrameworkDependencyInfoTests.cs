// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests
{
    public class FrameworkDependencyInfoTests
    {
        [Fact]
        public void EffectivePackageId_WithoutOverride_UsesConvention()
        {
            var dep = new FrameworkDependencyInfo
            {
                XCFrameworkPath = "/path/to/CardReader.xcframework",
                ModuleName = "CardReader"
            };
            Assert.Equal("CardReader.Swift.iOS", dep.EffectivePackageId);
        }

        [Fact]
        public void EffectivePackageId_WithOverride_UsesCustomId()
        {
            var dep = new FrameworkDependencyInfo
            {
                XCFrameworkPath = "/path/to/CardReader.xcframework",
                ModuleName = "CardReader",
                PackageId = "Custom.CardReader"
            };
            Assert.Equal("Custom.CardReader", dep.EffectivePackageId);
        }

        [Fact]
        public void EffectiveVersion_WithExtractedVersion_UsesExtracted()
        {
            var dep = new FrameworkDependencyInfo
            {
                XCFrameworkPath = "/path/to/CardReader.xcframework",
                ModuleName = "CardReader",
                PackageVersion = "2.3.1"
            };
            Assert.Equal("2.3.1", dep.EffectiveVersion);
        }

        [Fact]
        public void EffectiveVersion_ImplicitAndExplicitNullUseThePlaceholder()
        {
            var dep = new FrameworkDependencyInfo
            {
                XCFrameworkPath = "/path/to/CardReader.xcframework",
                ModuleName = "CardReader"
            };
            Assert.Equal("0.0.0", dep.EffectiveVersion);
            var explicitNull = new FrameworkDependencyInfo
            {
                XCFrameworkPath = dep.XCFrameworkPath,
                ModuleName = dep.ModuleName,
                PackageVersion = null,
            };
            Assert.Equal("0.0.0", explicitNull.EffectiveVersion);
        }

        [Fact]
        public void IsObjCOnly_DefaultFalse()
        {
            var dep = new FrameworkDependencyInfo
            {
                XCFrameworkPath = "/path/to/Lib.xcframework",
                ModuleName = "Lib"
            };
            Assert.False(dep.IsObjCOnly);
        }

        [Fact]
        public void IsObjCOnly_WhenSet_ReturnsTrue()
        {
            var dep = new FrameworkDependencyInfo
            {
                XCFrameworkPath = "/path/to/CardAuthorization.xcframework",
                ModuleName = "CardAuthorization",
                IsObjCOnly = true
            };
            Assert.True(dep.IsObjCOnly);
        }
    }
}
