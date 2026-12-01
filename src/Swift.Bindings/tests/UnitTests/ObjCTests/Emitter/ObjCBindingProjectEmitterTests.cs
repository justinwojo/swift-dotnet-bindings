// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Xml.Linq;
using BindingsGeneration.ObjC;
using Xunit;
using static BindingsGeneration.Tests.ObjCTests.ObjCTestHelpers;

namespace BindingsGeneration.Tests.ObjCTests;

public class ObjCBindingProjectEmitterTests
{

    private static ObjCBindingProjectOptions CreateOptions(string outputDir, string? packageId = null) =>
        new()
        {
            OutputDirectory = outputDir,
            ModuleName = "TestModule",
            SourceXCFrameworkPath = Path.Combine(outputDir, "..", "TestModule.xcframework"),
            PackageId = packageId,
        };

    [Fact]
    public void DefaultCompanionProject_DeclaresItsBindingInputsAndManagedOnlyPackaging()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var options = CreateOptions(tmpDir);
            var path = ObjCBindingProjectEmitter.Emit(options, Logger);
            Assert.Equal("TestModule.ObjC.iOS.csproj", Path.GetFileName(path));
            var text = File.ReadAllText(path);
            var project = XDocument.Parse(text);

            foreach (var (name, expected) in new[]
            {
                ("TargetFramework", PlatformInfoFactory.Create(ApplePlatform.iOS).PackTfm),
                ("IsBindingProject", "true"), ("EnableDefaultCompileItems", "false"),
                ("AllowUnsafeBlocks", "true"), ("IsPackable", "false"),
            })
            {
                var property = Assert.Single(project.Descendants(name));
                Assert.True(property.Value == expected, $"{name}: expected {expected}, got {property.Value}");
            }

            var api = Assert.Single(project.Descendants("ObjcBindingApiDefinition"));
            Assert.Equal("ApiDefinition.cs", (string?)api.Attribute("Include"));

            foreach (var (file, itemKind) in new[]
            {
                ("StructsAndEnums.cs", "ObjcBindingCoreSource"),
                (ObjCArrayOverloadsEmitter.FileName, "Compile"),
                (ObjCCategoryStaticsEmitter.FileName, "Compile"),
            })
            {
                var item = Assert.Single(project.Descendants(), element => (string?)element.Attribute("Include") == file);
                Assert.True(item.Name.LocalName == itemKind, $"{file}: expected {itemKind}, got {item.Name}");
                Assert.True((string?)item.Attribute("Condition") == $"Exists('{file}')", $"{file}: expected a conditional item");
            }

            var native = Assert.Single(project.Descendants("NativeReference"));
            Assert.Equal(Path.GetFullPath(options.SourceXCFrameworkPath), (string?)native.Attribute("Include"));
            Assert.Equal("Framework", (string?)native.Element("Kind"));
            Assert.Equal("false", (string?)native.Element("Pack"));
            Assert.DoesNotContain("SwiftBindings.Runtime", text);
            Assert.DoesNotContain("DisableRuntimeMarshalling", text);
            Assert.DoesNotContain("PackagePath", text);
            Assert.Empty(project.Descendants("PackageVersion"));
            Assert.Empty(project.Descendants("PackageId"));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void CustomPackageId_IsUsed()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var path = ObjCBindingProjectEmitter.Emit(CreateOptions(tmpDir, "MyCustom.Package"), Logger);
            Assert.EndsWith("MyCustom.Package.csproj", path);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void TargetFramework_HonorsPlatformVersionOverride()
    {
        // The --platform-version CLI override flows into PlatformInfo.PlatformVersion
        // and must reach the ObjC csproj's <TargetFramework> element so the parallel
        // Swift/ObjC ProjectReference pair stays consistent under non-default Apple
        // workload versions (e.g. iOS 26.2 publishing).
        var tmpDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var pi262 = PlatformInfoFactory.Create(ApplePlatform.iOS, "26.2");
            var opts = new ObjCBindingProjectOptions
            {
                OutputDirectory = tmpDir,
                ModuleName = "TestModule",
                SourceXCFrameworkPath = Path.Combine(tmpDir, "..", "TestModule.xcframework"),
                PlatformInfo = pi262,
            };
            ObjCBindingProjectEmitter.Emit(opts, Logger);
            var content = File.ReadAllText(Path.Combine(tmpDir, "TestModule.ObjC.iOS.csproj"));
            Assert.Contains("<TargetFramework>net10.0-ios26.2</TargetFramework>", content);
            Assert.DoesNotContain("net10.0-ios26.0", content);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void Companion_IsolatesObjOutput_ViaExplicitSdkImport()
    {
        // Gap 1.5 (obj-stomp): the companion and the Swift binding csproj are co-located in one
        // output directory. With the default obj/ both restore graphs write the same
        // obj/project.assets.json and the companion's (no Runtime ref) can win the race → Swift
        // CS0246. The companion relocates ONLY its own obj/bin via the explicit Sdk-import form
        // (BaseIntermediateOutputPath set before Sdk.props), leaving the Swift binding at the
        // default obj/ so tooling reading obj/project.assets.json at the fixed path is unaffected.
        var tmpDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            ObjCBindingProjectEmitter.Emit(CreateOptions(tmpDir), Logger);
            var content = File.ReadAllText(Path.Combine(tmpDir, "TestModule.ObjC.iOS.csproj"));
            Assert.Contains("<BaseIntermediateOutputPath>obj.objc/</BaseIntermediateOutputPath>", content);
            Assert.Contains("<Import Project=\"Sdk.props\" Sdk=\"Microsoft.NET.Sdk\" />", content);
            Assert.Contains("<Import Project=\"Sdk.targets\" Sdk=\"Microsoft.NET.Sdk\" />", content);
            // The relocation PropertyGroup must precede the Sdk.props import, else it is too late
            // (MSB3539/MSB3540) and the assets still land in the shared obj/.
            var baseIdx = content.IndexOf("<BaseIntermediateOutputPath>", StringComparison.Ordinal);
            var importIdx = content.IndexOf("<Import Project=\"Sdk.props\"", StringComparison.Ordinal);
            Assert.True(baseIdx >= 0 && importIdx > baseIdx,
                "BaseIntermediateOutputPath must be set before the Sdk.props import.");
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void FileWrittenToCorrectPath()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var path = ObjCBindingProjectEmitter.Emit(CreateOptions(tmpDir), Logger);
            Assert.True(File.Exists(path));
            Assert.Equal(Path.Combine(Path.GetFullPath(tmpDir), "TestModule.ObjC.iOS.csproj"), path);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    // Gap 2 (@objc:NSObject reverse-dispatch issue #40 "Class X is implemented in both …"): when the source framework's native is
    // a static archive AND a Swift wrapper carries the binding, the wrapper force-loads that archive
    // and is the sole native carrier. The companion must then DROP its own source NativeReference —
    // re-linking the same Mach-O would duplicate-register every ObjC class. Every other shape keeps
    // the reference (the companion is, or may be, the sole carrier).

    [Fact]
    public void NativeReference_Dropped_ForStaticSourceWithWrapper()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            ObjCBindingProjectEmitter.Emit(
                CreateOptions(tmpDir) with
                {
                    SourceNativeLinkage = NativeLinkage.Static,
                    HasWrapperXCFramework = true,
                },
                Logger);
            var content = File.ReadAllText(Path.Combine(tmpDir, "TestModule.ObjC.iOS.csproj"));
            // No source NativeReference: the wrapper is the sole carrier (single-registration).
            Assert.DoesNotContain("<NativeReference Include=\"", content);
            // The drop is documented in-place so the omission can't read as an accident.
            Assert.Contains("Source NativeReference dropped (Gap 2)", content);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Theory]
    // Static source but no wrapper: the companion IS the sole carrier — keep it.
    [InlineData(NativeLinkage.Static, false)]
    // Dynamic source (with or without wrapper): the reference is inert/deduped — keep it.
    [InlineData(NativeLinkage.Dynamic, true)]
    [InlineData(NativeLinkage.Dynamic, false)]
    public void NativeReference_Kept_WhenCompanionMayBeCarrier(
        NativeLinkage linkage, bool hasWrapper)
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            ObjCBindingProjectEmitter.Emit(
                CreateOptions(tmpDir) with
                {
                    SourceNativeLinkage = linkage,
                    HasWrapperXCFramework = hasWrapper,
                },
                Logger);
            var content = File.ReadAllText(Path.Combine(tmpDir, "TestModule.ObjC.iOS.csproj"));
            Assert.Contains("<NativeReference Include=\"", content);
            Assert.Contains("TestModule.xcframework", content);
            Assert.DoesNotContain("Source NativeReference dropped (Gap 2)", content);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }
}
