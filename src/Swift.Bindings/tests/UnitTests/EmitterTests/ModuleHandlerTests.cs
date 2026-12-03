// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for ModuleHandler functionality.
/// </summary>
public class ModuleHandlerTests
{
    #region Swift Import Emission Tests

    [Fact]
    public void EmitSwiftImports_IncludeTheModuleAndFoundation()
    {
        var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>());

        Assert.Contains("import TestModule", swiftOutput);

        Assert.Contains("import Foundation", swiftOutput);
    }

    [Fact]
    public void EmitSwiftImports_ImportsUIKitWhenInDependencies()
    {
        var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string> { "UIKit" });

        Assert.Contains("import UIKit", swiftOutput);
    }

    [Fact]
    public void EmitSwiftImports_ImportsAppKitWhenInDependencies()
    {
        var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string> { "AppKit" });

        Assert.Contains("import AppKit", swiftOutput);
    }

    [Fact]
    public void EmitSwiftImports_ImportsAppleFrameworksWhenInDependencies()
    {
        var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string> { "CoreGraphics", "AVFoundation" });

        Assert.Contains("import CoreGraphics", swiftOutput);
        Assert.Contains("import AVFoundation", swiftOutput);
    }

    [Fact]
    public void EmitSwiftImports_DoesNotImportUnknownDependencies()
    {
        // Dependencies not in the known Apple frameworks list should not be imported
        var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string> { "SomePrivateFramework", "ThirdPartyLib" });

        Assert.DoesNotContain("import SomePrivateFramework", swiftOutput);
        Assert.DoesNotContain("import ThirdPartyLib", swiftOutput);
    }

    [Fact]
    public void EmitSwiftImports_ImportsAreAtTopOfFile()
    {
        var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string> { "UIKit" });

        // Imports should be near the beginning of the output
        var importTestModuleIndex = swiftOutput.IndexOf("import TestModule");
        var importFoundationIndex = swiftOutput.IndexOf("import Foundation");
        var importUIKitIndex = swiftOutput.IndexOf("import UIKit");

        Assert.True(importTestModuleIndex >= 0, "import TestModule not found");
        Assert.True(importFoundationIndex >= 0, "import Foundation not found");
        Assert.True(importUIKitIndex >= 0, "import UIKit not found");

        // All imports should be near the top (first 200 characters)
        Assert.True(importTestModuleIndex < 200, "import TestModule should be near top of file");
        Assert.True(importFoundationIndex < 200, "import Foundation should be near top of file");
        Assert.True(importUIKitIndex < 200, "import UIKit should be near top of file");
    }

    [Fact]
    public void EmitSwiftImports_ImportsFrameworkForAsyncMethodReturnType()
    {
        var (_, swiftOutput) = EmitModuleWithDependencies(
            "TestModule",
            new List<string>(),
            moduleDecl =>
            {
                var asyncType = new ClassDecl
                {
                    Name = "ImageLoader",
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.ImageLoader"),
                    MangledName = "$s10TestModule11ImageLoaderCN",
                    Properties = new List<PropertyDecl>(),
                    Methods = new List<MethodDecl>(),
                    Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(),
                    Subscripts = new List<SubscriptDecl>(),
                    GenericParameters = new List<GenericArgumentDecl>(),
                    Conformances = new List<TypeConformance>(),
                    ParentDecl = moduleDecl,
                    ModuleDecl = moduleDecl
                };
                asyncType.Methods.Add(new MethodDecl
                {
                    Name = "fetchImage",
                    MangledName = "$s10TestModule11ImageLoaderC10fetchImageSo7UIImageCyYaF",
                    MethodType = MethodType.Instance,
                    IsConstructor = false,
                    CSSignature = new List<ArgumentDecl>
                    {
                        new()
                        {
                            SwiftTypeSpec = new NamedTypeSpec("UIKit.UIImage"),
                            Name = string.Empty,
                            PrivateName = string.Empty,
                            IsInOut = false,
                            IsGeneric = false,
                            ParentDecl = null,
                            ModuleDecl = moduleDecl
                        }
                    },
                    Throws = false,
                    IsAsync = true,
                    GenericParameters = new List<GenericArgumentDecl>(),
                    IsSynthesizedAccessor = false,
                    ParentDecl = asyncType,
                    ModuleDecl = moduleDecl
                });
                moduleDecl.Types.Add(asyncType);
            });

        Assert.Contains("import UIKit", swiftOutput);
    }

    [Fact]
    public void EmitSwiftImports_ImportsFrameworkForProtocolSignatures()
    {
        var (_, swiftOutput) = EmitModuleWithDependencies(
            "TestModule",
            new List<string>(),
            moduleDecl =>
            {
                moduleDecl.Protocols.Add(new ProtocolDecl
                {
                    Name = "Renderer",
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Renderer"),
                    MangledName = "$s10TestModule8RendererP",
                    Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(),
                    GenericSignature = null,
                    AssociatedTypes = new List<AssociatedTypeDecl>(),
                    InheritedProtocols = new List<NamedTypeSpec>(),
                    IsClassBound = false,
                    HasSelfRequirement = false,
                    Properties = new List<PropertyDecl>
                    {
                        new()
                        {
                            Name = "layer",
                            SwiftTypeSpec = new NamedTypeSpec("QuartzCore.CALayer"),
                            IsStatic = false,
                            HasStorage = false,
                            Accessors = new List<AccessorDecl>(),
                            ParentDecl = null,
                            ModuleDecl = moduleDecl
                        }
                    },
                    Methods = new List<MethodDecl>(),
                    Subscripts = new List<SubscriptDecl>(),
                    ParentDecl = moduleDecl,
                    ModuleDecl = moduleDecl
                });
            });

        Assert.Contains("import QuartzCore", swiftOutput);
    }

    [Fact]
    public void EmitSwiftImports_DeduplicatesAndSortsFrameworkImports()
    {
        var (_, swiftOutput) = EmitModuleWithDependencies(
            "TestModule",
            new List<string> { "UIKit", "CoreGraphics", "UIKit" },
            moduleDecl =>
            {
                var protocol = new ProtocolDecl
                {
                    Name = "Painter",
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Painter"),
                    MangledName = "$s10TestModule7PainterP",
                    Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(),
                    GenericSignature = null,
                    AssociatedTypes = new List<AssociatedTypeDecl>(),
                    InheritedProtocols = new List<NamedTypeSpec>(),
                    IsClassBound = false,
                    HasSelfRequirement = false,
                    Properties = new List<PropertyDecl>(),
                    Methods = new List<MethodDecl>
                    {
                        new()
                        {
                            Name = "draw",
                            MangledName = "$s10TestModule7PainterP4drawyy10CoreImage7CIImageVF",
                            MethodType = MethodType.Instance,
                            IsConstructor = false,
                            CSSignature = new List<ArgumentDecl>
                            {
                                new()
                                {
                                    SwiftTypeSpec = new TupleTypeSpec(new List<TypeSpec>()),
                                    Name = string.Empty,
                                    PrivateName = string.Empty,
                                    IsInOut = false,
                                    IsGeneric = false,
                                    ParentDecl = null,
                                    ModuleDecl = moduleDecl
                                },
                                new()
                                {
                                    SwiftTypeSpec = new NamedTypeSpec("CoreImage.CIImage"),
                                    Name = "image",
                                    PrivateName = "image",
                                    IsInOut = false,
                                    IsGeneric = false,
                                    ParentDecl = null,
                                    ModuleDecl = moduleDecl
                                }
                            },
                            Throws = false,
                            IsAsync = false,
                            GenericParameters = new List<GenericArgumentDecl>(),
                            IsSynthesizedAccessor = false,
                            ParentDecl = null,
                            ModuleDecl = moduleDecl
                        }
                    },
                    Subscripts = new List<SubscriptDecl>(),
                    ParentDecl = moduleDecl,
                    ModuleDecl = moduleDecl
                };
                moduleDecl.Protocols.Add(protocol);
            });

        Assert.Equal(1, EmitterTestHelpers.CountOccurrences(swiftOutput, "import UIKit"));
        Assert.Equal(1, EmitterTestHelpers.CountOccurrences(swiftOutput, "import CoreGraphics"));
        Assert.Equal(1, EmitterTestHelpers.CountOccurrences(swiftOutput, "import CoreImage"));
        Assert.True(swiftOutput.IndexOf("import CoreGraphics") < swiftOutput.IndexOf("import CoreImage"));
        Assert.True(swiftOutput.IndexOf("import CoreImage") < swiftOutput.IndexOf("import UIKit"));
    }

    [Fact]
    public void EmitSwiftImports_ImportsSiblingModuleReferencedByType()
    {
        // Regression: FamilyControls protocols reference ManagedSettings.Token without
        // ManagedSettings appearing in the module's declared dependencies list.
        // The scanner must still emit `import ManagedSettings`.
        var (_, swiftOutput) = EmitModuleWithDependencies(
            "FamilyControls",
            new List<string>(),
            moduleDecl =>
            {
                var protocol = new ProtocolDecl
                {
                    Name = "TokenHolder",
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("FamilyControls.TokenHolder"),
                    MangledName = "$s14FamilyControls11TokenHolderP",
                    Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(),
                    GenericSignature = null,
                    AssociatedTypes = new List<AssociatedTypeDecl>(),
                    InheritedProtocols = new List<NamedTypeSpec>(),
                    IsClassBound = false,
                    HasSelfRequirement = false,
                    Properties = new List<PropertyDecl>
                    {
                        CreateProtocolProperty("token", "ManagedSettings.Token", moduleDecl)
                    },
                    Methods = new List<MethodDecl>(),
                    Subscripts = new List<SubscriptDecl>(),
                    ParentDecl = moduleDecl,
                    ModuleDecl = moduleDecl
                };
                moduleDecl.Protocols.Add(protocol);
            });

        Assert.Contains("import ManagedSettings", swiftOutput);
    }

    [Fact]
    public void EmitSwiftImports_ImportsMatterWhenMatterSupportSurfaceReferencesIt()
    {
        // Regression for the MatterSupport wrapper-import gap. MatterAddDeviceRequest.setupPayload has type
        // Matter.MTRSetupPayload; the wrapper Swift must emit `import Matter` or swiftc
        // fails with "cannot find type 'Matter' in scope". The gate is now data-driven via
        // apple-frameworks.json's wrapperImportable field — Matter has it set.
        var (_, swiftOutput) = EmitModuleWithDependencies(
            "MatterSupport",
            new List<string>(),
            moduleDecl =>
            {
                var protocol = new ProtocolDecl
                {
                    Name = "MatterAddDeviceRequest",
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("MatterSupport.MatterAddDeviceRequest"),
                    MangledName = "$s13MatterSupport22MatterAddDeviceRequestP",
                    Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(),
                    GenericSignature = null,
                    AssociatedTypes = new List<AssociatedTypeDecl>(),
                    InheritedProtocols = new List<NamedTypeSpec>(),
                    IsClassBound = false,
                    HasSelfRequirement = false,
                    Properties = new List<PropertyDecl>
                    {
                        CreateProtocolProperty("setupPayload", "Matter.MTRSetupPayload", moduleDecl)
                    },
                    Methods = new List<MethodDecl>(),
                    Subscripts = new List<SubscriptDecl>(),
                    ParentDecl = moduleDecl,
                    ModuleDecl = moduleDecl
                };
                moduleDecl.Protocols.Add(protocol);
            });

        // Whole-line assert: substring "import Matter" also matches the unconditional bound-
        // module line "import MatterSupport", so the original bug would have passed an
        // Assert.Contains check. Split on newlines and require an exact `import Matter` line.
        var importLines = swiftOutput.Split('\n').Select(l => l.TrimEnd('\r'));
        Assert.Contains("import Matter", importLines);
        Assert.Contains("import MatterSupport", importLines);
    }

    [Fact]
    public void EmitSwiftImports_RemapsSpiModuleToPublicCounterpart()
    {
        // Regression: types from SPI (`_`-prefixed) Swift modules registered with a
        // namespaceRemap must import the public counterpart, not the SPI name.
        var (_, swiftOutput) = EmitModuleWithDependencies(
            "TestModule",
            new List<string>(),
            moduleDecl =>
            {
                var protocol = new ProtocolDecl
                {
                    Name = "LocationSource",
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.LocationSource"),
                    MangledName = "$s10TestModule14LocationSourceP",
                    Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(),
                    GenericSignature = null,
                    AssociatedTypes = new List<AssociatedTypeDecl>(),
                    InheritedProtocols = new List<NamedTypeSpec>(),
                    IsClassBound = false,
                    HasSelfRequirement = false,
                    Properties = new List<PropertyDecl>
                    {
                        CreateProtocolProperty("current", "_LocationEssentials.CLLocation", moduleDecl)
                    },
                    Methods = new List<MethodDecl>(),
                    Subscripts = new List<SubscriptDecl>(),
                    ParentDecl = moduleDecl,
                    ModuleDecl = moduleDecl
                };
                moduleDecl.Protocols.Add(protocol);
            });

        Assert.Contains("import CoreLocation", swiftOutput);
        Assert.DoesNotContain("import _LocationEssentials", swiftOutput);
    }

    #endregion

    #region Dependency Module Import Tests

    [Fact]
    public void EmitSwiftImports_ImportsDependencyModuleNames_LegacyFallbackWhenNoSwiftInterface()
    {
        // Backward-compat: when SwiftInterfacePath is null (apple-framework-mode unit tests,
        // direct-mode without `-s/--swiftinterface`, etc.) the emitter falls back to legacy
        // emit-all behavior so every DependencyModuleNames entry still produces an import.
        var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
            moduleDecl =>
            {
                moduleDecl.DependencyModuleNames = new List<string> { "DocScan" };
            });

        Assert.Contains("import DocScan", swiftOutput);
    }

    [Fact]
    public void EmitSwiftImports_EmitsDirectlyImportedDependency()
    {
        // When SwiftInterfacePath is set and the bound module's source explicitly
        // `import`s the dep module, the wrapper emits the matching `import` line.
        var interfaceFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(interfaceFile,
                "// swift-interface-format-version: 1.0\n" +
                "import Foundation\n" +
                "import RecaptchaInterop\n" +
                "public struct Marker {}\n");

            var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
                moduleDecl =>
                {
                    moduleDecl.DependencyModuleNames = new List<string> { "RecaptchaInterop" };
                    moduleDecl.SwiftInterfacePath = interfaceFile;
                });

            Assert.Contains("import RecaptchaInterop", swiftOutput);
        }
        finally
        {
            File.Delete(interfaceFile);
        }
    }

    [Fact]
    public void EmitSwiftImports_GuardsAModuleOnlySomeSliceSdksShip()
    {
        // One wrapper source compiles for every slice. Xcode 27.2's MetalPerformanceShadersGraph
        // imports CoreAI in its device interface, and the simulator SDKs carry no CoreAI, so a plain
        // import of it fails the simulator slice; it is imported under canImport instead.
        var root = Path.Combine(Path.GetTempPath(), "sb-fake-sdk-" + Guid.NewGuid().ToString("N"));
        var simulator = Path.Combine(root, "simulator");
        var device = Path.Combine(root, "device");
        var interfaceFile = Path.GetTempFileName();
        try
        {
            SdkPublicModuleNamesTests.WriteSdkModule(simulator, "Frameworks", "SharedKit", null);
            SdkPublicModuleNamesTests.WriteSdkModule(device, "Frameworks", "SharedKit", null);
            SdkPublicModuleNamesTests.WriteSdkModule(device, "Frameworks", "DeviceOnlyKit", null);
            File.WriteAllText(interfaceFile,
                "// swift-interface-format-version: 1.0\n" +
                "import Foundation\n" +
                "import DeviceOnlyKit\n" +
                "import SharedKit\n" +
                "public struct Marker {}\n");

            string swiftOutput;
            using (SdkPublicModuleNames.Install(new SdkPublicModuleNames(simulator, device)))
            {
                (_, swiftOutput) = EmitModuleWithDependencies("Bound", new List<string>(),
                    moduleDecl =>
                    {
                        moduleDecl.DependencyModuleNames = new List<string> { "DeviceOnlyKit", "SharedKit" };
                        moduleDecl.SwiftInterfacePath = interfaceFile;
                    });
            }

            var lines = swiftOutput.Split('\n').ToList();
            var guarded = lines.IndexOf("import DeviceOnlyKit");
            Assert.True(guarded > 0, swiftOutput);
            Assert.Equal("#if canImport(DeviceOnlyKit)", lines[guarded - 1]);
            Assert.Equal("#endif", lines[guarded + 1]);
            var shared = lines.IndexOf("import SharedKit");
            Assert.True(shared > 0, swiftOutput);
            Assert.NotEqual("#if canImport(SharedKit)", lines[shared - 1]);
            Assert.Contains("import Bound", lines);
            Assert.DoesNotContain("#if canImport(Bound)", lines);
        }
        finally
        {
            File.Delete(interfaceFile);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void EmitSwiftImports_ImportsImplementationDetailThroughItsPublicModule()
    {
        // Swift 6.4 SDK modules that are implementation details of an umbrella declare
        // `-public-module-name <Umbrella>`; swiftc refuses `import Detail` when Detail is loaded
        // from the SDK. An umbrella that `@_exported`-imports such modules re-exports them, so the
        // wrapper must name the umbrella once and never the detail modules.
        var sdk = Path.Combine(Path.GetTempPath(), "sb-fake-sdk-" + Guid.NewGuid().ToString("N"));
        var interfaceFile = Path.GetTempFileName();
        try
        {
            SdkPublicModuleNamesTests.WriteSdkModule(sdk, "SubFrameworks", "RenderDetail", "Umbrella");
            SdkPublicModuleNamesTests.WriteSdkModule(sdk, "Frameworks", "TypeSupport", "Sibling");
            File.WriteAllText(interfaceFile,
                "// swift-interface-format-version: 1.0\n" +
                "import Foundation\n" +
                "@_exported public import RenderDetail\n" +
                "import TypeSupport\n" +
                "public struct Marker {}\n");

            string swiftOutput;
            using (SdkPublicModuleNames.Install(new SdkPublicModuleNames(sdk)))
            {
                (_, swiftOutput) = EmitModuleWithDependencies("Umbrella", new List<string>(),
                    moduleDecl =>
                    {
                        moduleDecl.DependencyModuleNames = new List<string> { "RenderDetail", "TypeSupport" };
                        moduleDecl.SwiftInterfacePath = interfaceFile;
                    });
            }

            var imports = swiftOutput.Split('\n').Where(l => l.StartsWith("import ", StringComparison.Ordinal)).ToList();
            Assert.Contains("import Umbrella", imports);
            Assert.Contains("import Sibling", imports);
            Assert.DoesNotContain("import RenderDetail", imports);
            Assert.DoesNotContain("import TypeSupport", imports);
            Assert.Single(imports, l => l == "import Umbrella");
        }
        finally
        {
            File.Delete(interfaceFile);
            if (Directory.Exists(sdk))
                Directory.Delete(sdk, recursive: true);
        }
    }

    [Fact]
    public void EmitSwiftImports_FiltersUnreferencedDependency()
    {
        // Regression: the validation pipeline auto-broadcasts every sibling xcframework
        // as `--framework-dependency`, including C++-only siblings (a utility
        // library, an RPC stack, a key-value store). The bound module's swiftinterface doesn't import them,
        // and their Clang umbrella headers can't compile in swiftc without `-Xcc
        // -std=c++17` flags. EmitSwiftImports must drop unreferenced deps when a
        // swiftinterface is available.
        var interfaceFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(interfaceFile,
                "// swift-interface-format-version: 1.0\n" +
                "import Foundation\n" +
                "public struct Marker {}\n");

            var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
                moduleDecl =>
                {
                    moduleDecl.DependencyModuleNames = new List<string> { "cxxcore" };
                    moduleDecl.SwiftInterfacePath = interfaceFile;
                });

            Assert.DoesNotContain("import cxxcore", swiftOutput);
        }
        finally
        {
            File.Delete(interfaceFile);
        }
    }

    [Theory]
    [InlineData("CloudPlatformSdkRemoteConfigInterop.RemoteConfigInterop")]
    // Swift 6.4 prints every qualified name with a module selector.
    [InlineData("CloudPlatformSdkRemoteConfigInterop::RemoteConfigInterop")]
    public void EmitSwiftImports_EmitsDependencyReferencedAsQualifier(string qualifiedName)
    {
        // Regression: a module references a sibling's type inline in its swiftinterface
        // (cross-module protocol cast) but has no explicit `import SiblingModule` line.
        // The filter must keep the dep when its module name appears as a type qualifier —
        // otherwise the wrapper compile fails with "cannot find type 'X' in scope".
        var interfaceFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(interfaceFile,
                "// swift-interface-format-version: 1.0\n" +
                "import Foundation\n" +
                "public class Foo {\n" +
                $"  public func bar() -> (any {qualifiedName})? {{ nil }}\n" +
                "}\n");

            var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
                moduleDecl =>
                {
                    moduleDecl.DependencyModuleNames = new List<string> { "CloudPlatformSdkRemoteConfigInterop" };
                    moduleDecl.SwiftInterfacePath = interfaceFile;
                });

            Assert.Contains("import CloudPlatformSdkRemoteConfigInterop", swiftOutput);
        }
        finally
        {
            File.Delete(interfaceFile);
        }
    }

    [Fact]
    public void EmitSwiftImports_QualifierMatchIsWholeWord()
    {
        // `FooBar` in the swiftinterface must NOT count as a reference to module `Foo`.
        // Word-boundary matching is what keeps "cxxcore" from being preserved when a
        // bound module mentions some unrelated `cxxcoreBenchmark` symbol.
        var interfaceFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(interfaceFile,
                "// swift-interface-format-version: 1.0\n" +
                "import Foundation\n" +
                "public class FooBar { public init() {} }\n");

            var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
                moduleDecl =>
                {
                    moduleDecl.DependencyModuleNames = new List<string> { "Foo" };
                    moduleDecl.SwiftInterfacePath = interfaceFile;
                });

            // `Foo` is in DependencyModuleNames but only appears as a prefix of `FooBar`
            // in the interface. Whole-word match must reject it.
            Assert.DoesNotContain("import Foo\n", swiftOutput);
        }
        finally
        {
            File.Delete(interfaceFile);
        }
    }

    [Fact]
    public void EmitSwiftImports_EmitsDeclaredImportEvenWhenDependencyModuleNamesEmpty()
    {
        // Regression: some SDKs ship as static archives, so otool-based
        // auto-detection finds nothing and DependencyModuleNames stays empty during
        // generation. The bound module's swiftinterface still declares `import X` for
        // every sibling its public API needs. The wrapper must emit those declared
        // imports directly — without them, the wrapper compile fails with
        // "cannot find type 'X' in scope" when the sibling is broadcast via
        // --framework-dependency at compile time.
        var interfaceFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(interfaceFile,
                "// swift-interface-format-version: 1.0\n" +
                "import CloudPlatformSdkRemoteConfigInterop\n" +
                "import Foundation\n" +
                "import Swift\n" +
                "import _Concurrency\n" +
                "import _StringProcessing\n" +
                "public struct Marker {}\n");

            var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
                moduleDecl =>
                {
                    moduleDecl.DependencyModuleNames = new List<string>();
                    moduleDecl.SwiftInterfacePath = interfaceFile;
                });

            Assert.Contains("import CloudPlatformSdkRemoteConfigInterop", swiftOutput);
            // Stdlib internals must be dropped.
            Assert.DoesNotContain("import _Concurrency", swiftOutput);
            Assert.DoesNotContain("import _StringProcessing", swiftOutput);
        }
        finally
        {
            File.Delete(interfaceFile);
        }
    }

    [Fact]
    public void EmitSwiftImports_SkipsAppleFrameworkDeclaredImports()
    {
        // Regression: when a module's swiftinterface declares `import Network` but the
        // module has a type that collides with `Network.Framer`, emitting `import Network`
        // unconditionally causes swiftc to fail with "ambiguous type lookup". Apple
        // frameworks are imported on demand by the scanned-imports mechanism only when
        // a wrapper signature actually references one of their types. Declared-but-
        // unreferenced Apple imports must be skipped.
        var interfaceFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(interfaceFile,
                "// swift-interface-format-version: 1.0\n" +
                "import Network\n" +
                "import Foundation\n" +
                "public class Framer { public init() {} }\n");

            var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
                moduleDecl =>
                {
                    moduleDecl.DependencyModuleNames = new List<string>();
                    moduleDecl.SwiftInterfacePath = interfaceFile;
                });

            // Network is a known Apple framework — must NOT be emitted just because it
            // appears in the bound module's swiftinterface.
            Assert.DoesNotContain("import Network", swiftOutput);
        }
        finally
        {
            File.Delete(interfaceFile);
        }
    }

    [Fact]
    public void EmitSwiftImports_SkipsImplementationOnlyDeclaredImport()
    {
        // Regression: `@_implementationOnly import cxxcore` in the bound module's
        // swiftinterface must NOT carry into the wrapper. cxxcore is a C++-only sibling
        // and swiftc cannot load it without -Xcc -std=c++17. Non-public attribute
        // imports are not part of the wrapper's compile surface.
        var interfaceFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(interfaceFile,
                "// swift-interface-format-version: 1.0\n" +
                "@_implementationOnly import cxxcore\n" +
                "import Foundation\n" +
                "public struct Marker {}\n");

            var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
                moduleDecl =>
                {
                    moduleDecl.DependencyModuleNames = new List<string>();
                    moduleDecl.SwiftInterfacePath = interfaceFile;
                });

            Assert.DoesNotContain("import cxxcore", swiftOutput);
        }
        finally
        {
            File.Delete(interfaceFile);
        }
    }

    [Fact]
    public void EmitSwiftImports_SkipsNonPublicImportEvenWhenInDependencyModuleNames()
    {
        // Regression: a sibling listed in DependencyModuleNames (because the
        // upstream resolver auto-broadcasts it as `--framework-dependency`) MUST
        // still be dropped when the bound module marks it `@_implementationOnly`
        // / `private` / `internal` / `fileprivate` / `package`. Without the
        // non-public filter, the DependencyModuleNames branch short-circuits
        // the public-import checks and emits `import cxxcore` anyway.
        var interfaceFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(interfaceFile,
                "// swift-interface-format-version: 1.0\n" +
                "private import cxxcore\n" +
                "import Foundation\n" +
                "public struct Marker {}\n");

            var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
                moduleDecl =>
                {
                    moduleDecl.DependencyModuleNames = new List<string> { "cxxcore" };
                    moduleDecl.SwiftInterfacePath = interfaceFile;
                });

            Assert.DoesNotContain("import cxxcore", swiftOutput);
        }
        finally
        {
            File.Delete(interfaceFile);
        }
    }

    [Fact]
    public void EmitSwiftImports_DependencyModulesDoNotDuplicateSelf()
    {
        var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
            moduleDecl =>
            {
                moduleDecl.DependencyModuleNames = new List<string> { "TestModule" };
            });

        // "import TestModule" should appear exactly once (from the standard module import, not the dependency)
        Assert.Equal(1, EmitterTestHelpers.CountOccurrences(swiftOutput, "import TestModule"));
    }

    [Fact]
    public void EmitSwiftImports_DependencyModulesDoNotDuplicateAppleFramework()
    {
        var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string> { "UIKit" },
            moduleDecl =>
            {
                moduleDecl.DependencyModuleNames = new List<string> { "UIKit" };
            });

        // UIKit is already imported via the Apple frameworks path — should appear only once
        Assert.Equal(1, EmitterTestHelpers.CountOccurrences(swiftOutput, "import UIKit"));
    }

    [Fact]
    public void EmitSwiftImports_RemapsDependencyModuleThroughCompileImport()
    {
        // Regression: dependency modules (--framework-dependency) marked @_implementationOnly
        // by their umbrella must be remapped at the literal import line, just like the primary
        // module is. Otherwise a sibling module that depends on RealityFoundation would emit
        // `import RealityFoundation` and hit the same @_implementationOnly compiler error that affects primaries.
        var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
            moduleDecl =>
            {
                moduleDecl.DependencyModuleNames = new List<string> { "RealityFoundation" };
            });

        Assert.Contains("import RealityKit", swiftOutput);
        Assert.DoesNotContain("import RealityFoundation", swiftOutput);
    }

    [Fact]
    public void EmitSwiftImports_RemapDedupesAgainstPrimaryUmbrella()
    {
        // RealityKit binding itself: the primary module already emits `import RealityKit`.
        // A dependency on RealityFoundation must remap to RealityKit and dedupe — the line
        // should appear exactly once.
        var (_, swiftOutput) = EmitModuleWithDependencies("RealityKit", new List<string>(),
            moduleDecl =>
            {
                moduleDecl.DependencyModuleNames = new List<string> { "RealityFoundation" };
            });

        Assert.Equal(1, EmitterTestHelpers.CountOccurrences(swiftOutput, "import RealityKit"));
        Assert.DoesNotContain("import RealityFoundation", swiftOutput);
    }

    #endregion

    #region EveryProtocol Unsupported Module Tests

    [Fact]
    public void EmitEveryProtocol_SkipsProtocolWithSwiftUIPropertyTypes()
    {
        var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
            moduleDecl =>
            {
                var protocol = new ProtocolDecl
                {
                    Name = "ThemeProtocol",
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.ThemeProtocol"),
                    MangledName = "$s10TestModule13ThemeProtocolP",
                    Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(),
                    GenericSignature = null,
                    AssociatedTypes = new List<AssociatedTypeDecl>(),
                    InheritedProtocols = new List<NamedTypeSpec>(),
                    IsClassBound = false,
                    HasSelfRequirement = false,
                    Properties = new List<PropertyDecl>
                    {
                        CreateProtocolProperty("primaryColor", "SwiftUI.Color", moduleDecl)
                    },
                    Methods = new List<MethodDecl>(),
                    Subscripts = new List<SubscriptDecl>(),
                    ParentDecl = moduleDecl,
                    ModuleDecl = moduleDecl
                };
                moduleDecl.Protocols.Add(protocol);
            });

        // Should NOT contain vtable struct or extension for ThemeProtocol
        Assert.DoesNotContain("ThemeProtocol_vtable", swiftOutput);
        Assert.DoesNotContain("extension EveryProtocol: TestModule.ThemeProtocol", swiftOutput);
    }

    [Fact]
    public void EmitEveryProtocol_EmitsProtocolWithSupportedTypes()
    {
        var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
            moduleDecl =>
            {
                var protocol = new ProtocolDecl
                {
                    Name = "CounterProtocol",
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.CounterProtocol"),
                    MangledName = "$s10TestModule15CounterProtocolP",
                    Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(),
                    GenericSignature = null,
                    AssociatedTypes = new List<AssociatedTypeDecl>(),
                    InheritedProtocols = new List<NamedTypeSpec>(),
                    IsClassBound = false,
                    HasSelfRequirement = false,
                    Properties = new List<PropertyDecl>
                    {
                        CreateProtocolProperty("count", "Swift.Int", moduleDecl)
                    },
                    Methods = new List<MethodDecl>(),
                    Subscripts = new List<SubscriptDecl>(),
                    ParentDecl = moduleDecl,
                    ModuleDecl = moduleDecl
                };
                moduleDecl.Protocols.Add(protocol);
            });

        // Should contain extension conformance for CounterProtocol
        Assert.Contains("extension EveryProtocol: TestModule.CounterProtocol", swiftOutput);
    }

    [Fact]
    public void Emit_EntityRootedProtocol_RoutesThroughEveryEntityProtocolViaModulePipeline()
    {
        // Failure B end-to-end through the real ModuleHandler.Emit pipeline:
        // the class-superclass filter at the LINQ-pipeline gate must let
        // an Entity-rooted protocol through, the EmitEveryProtocolClass
        // pre-scan must register the Entity-base flag, EveryEntityProtocol
        // (+ four @_cdecl wrappers) must be emitted, and the per-protocol
        // routing must hang the extension off EveryEntityProtocol rather
        // than skip it via HasClassSuperclassRequirement. The direct-emitter
        // unit tests in EveryProtocolEmitterTests cover the pre-scan in
        // isolation; this test exercises the integration so the filter
        // exception, pre-scan list, and conformance routing stay in sync.
        var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
            customizeModule: module =>
            {
                var protocol = new ProtocolDecl
                {
                    Name = "HasAnchoring",
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.HasAnchoring"),
                    MangledName = "$s10TestModule12HasAnchoringP",
                    Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(),
                    GenericSignature = null,
                    AssociatedTypes = new List<AssociatedTypeDecl>(),
                    InheritedProtocols = new List<NamedTypeSpec>
                    {
                        new("RealityFoundation.Entity"),
                    },
                    IsClassBound = false,
                    HasSelfRequirement = false,
                    Properties = new List<PropertyDecl>
                    {
                        CreateProtocolProperty("anchorIdentifier", "Swift.Int", module),
                    },
                    Methods = new List<MethodDecl>(),
                    Subscripts = new List<SubscriptDecl>(),
                    ParentDecl = module,
                    ModuleDecl = module,
                };
                module.Protocols.Add(protocol);
                module.Types.Add(protocol);
            },
            registerExtraTypes: typeDatabase =>
            {
                var realityFoundation = new ModuleTypeDatabase(
                    "RealityFoundation",
                    "/fake/RealityFoundation.framework/RealityFoundation");
                var entityName = SwiftTypeName.FromModuleQualifiedName("RealityFoundation.Entity");
                realityFoundation.RegisterType(entityName, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("RealityFoundation", "Entity"),
                    SwiftTypeName = entityName,
                    MetadataAccessor = "$s17RealityFoundation6EntityCMa",
                    Flags = TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Class,
                });
                typeDatabase.AddModuleDatabase(realityFoundation);
            });

        // EveryEntityProtocol class definition must be emitted, gated on
        // AnyEntityBaseUsed in EmitEveryProtocolClass — without the filter
        // exception, the protocol never reaches suitableProtocols, the
        // pre-scan finds nothing, and AnyEntityBaseUsed stays false.
        Assert.Contains("public final class EveryEntityProtocol", swiftOutput);
        Assert.Contains("@_cdecl(\"SBW_CreateEveryEntityProtocol\")", swiftOutput);
        Assert.Contains("@_cdecl(\"SBW_ReleaseEveryEntityProtocol\")", swiftOutput);
        Assert.Contains("@_cdecl(\"SBW_GetMetadata_EveryEntityProtocol\")", swiftOutput);
        Assert.Contains("@_cdecl(\"SBW_SetEveryEntityProtocolDeinitCallback\")", swiftOutput);

        // The per-protocol conformance extension must hang off
        // EveryEntityProtocol — not EveryProtocol or EveryObjCProtocol.
        Assert.Contains("extension EveryEntityProtocol: TestModule.HasAnchoring", swiftOutput);
        Assert.DoesNotContain("extension EveryProtocol: TestModule.HasAnchoring", swiftOutput);
        Assert.DoesNotContain("extension EveryObjCProtocol: TestModule.HasAnchoring", swiftOutput);
    }

    [Fact]
    public void Emit_NonEntityClassSuperclassProtocol_StillSkippedByModulePipeline()
    {
        // Negative counterpart to the Entity test above. A protocol whose
        // class-superclass requirement is anything other than Entity
        // (eg UIGestureRecognizer) must still be filtered out by the
        // suitableProtocols pipeline — the exception added to the filter
        // is Entity-specific. Without this assertion, a regression that
        // widens IsEntityRootedProtocol would silently produce extensions
        // EveryEntityProtocol cannot satisfy at the Swift type-check.
        var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
            customizeModule: module =>
            {
                var protocol = new ProtocolDecl
                {
                    Name = "GestureProto",
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.GestureProto"),
                    MangledName = "$s10TestModule12GestureProtoP",
                    Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(),
                    GenericSignature = null,
                    AssociatedTypes = new List<AssociatedTypeDecl>(),
                    InheritedProtocols = new List<NamedTypeSpec>
                    {
                        new("UIKit.UIGestureRecognizer"),
                    },
                    IsClassBound = false,
                    HasSelfRequirement = false,
                    Properties = new List<PropertyDecl>
                    {
                        CreateProtocolProperty("gestureId", "Swift.Int", module),
                    },
                    Methods = new List<MethodDecl>(),
                    Subscripts = new List<SubscriptDecl>(),
                    ParentDecl = module,
                    ModuleDecl = module,
                };
                module.Protocols.Add(protocol);
                module.Types.Add(protocol);
            },
            registerExtraTypes: typeDatabase =>
            {
                var uikit = new ModuleTypeDatabase("UIKit", "/fake/UIKit.framework/UIKit");
                var gestureName = SwiftTypeName.FromModuleQualifiedName("UIKit.UIGestureRecognizer");
                uikit.RegisterType(gestureName, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("UIKit", "UIGestureRecognizer"),
                    SwiftTypeName = gestureName,
                    MetadataAccessor = "$sSo19UIGestureRecognizerCMa",
                    Flags = TypeRecordFlags.ObjCBridged | TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Class,
                });
                typeDatabase.AddModuleDatabase(uikit);
            });

        Assert.DoesNotContain("public final class EveryEntityProtocol", swiftOutput);
        Assert.DoesNotContain("extension EveryEntityProtocol: TestModule.GestureProto", swiftOutput);
        Assert.DoesNotContain("extension EveryProtocol: TestModule.GestureProto", swiftOutput);
        Assert.DoesNotContain("extension EveryObjCProtocol: TestModule.GestureProto", swiftOutput);
    }

    #endregion

    #region Protocol Proxy Emission Coupling Tests

    [Fact]
    public void Emit_SkipsProxyForProtocolWithSwiftUIMembers()
    {
        // Adds protocol to both Types (for C# emission via HandleBaseDecl) and Protocols (for Swift EveryProtocol).
        // Verifies that the C# interface IS emitted but the proxy class is NOT.
        var (csOutput, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
            moduleDecl =>
            {
                var protocol = new ProtocolDecl
                {
                    Name = "ThemeProtocol",
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.ThemeProtocol"),
                    MangledName = "$s10TestModule13ThemeProtocolP",
                    Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(),
                    GenericSignature = null,
                    AssociatedTypes = new List<AssociatedTypeDecl>(),
                    InheritedProtocols = new List<NamedTypeSpec>(),
                    IsClassBound = false,
                    HasSelfRequirement = false,
                    Properties = new List<PropertyDecl>
                    {
                        CreateProtocolProperty("primaryColor", "SwiftUI.Color", moduleDecl)
                    },
                    Methods = new List<MethodDecl>(),
                    Subscripts = new List<SubscriptDecl>(),
                    ParentDecl = moduleDecl,
                    ModuleDecl = moduleDecl
                };
                moduleDecl.Protocols.Add(protocol);
                moduleDecl.Types.Add(protocol);
            });

        // C# interface should be emitted
        Assert.Contains("public interface IThemeProtocol", csOutput);

        // C# proxy class should NOT be emitted (would reference non-existent Swift symbols)
        Assert.DoesNotContain("ThemeProtocolProxy", csOutput);

        // Swift EveryProtocol conformance should NOT be emitted
        Assert.DoesNotContain("ThemeProtocol_vtable", swiftOutput);
        Assert.DoesNotContain("extension EveryProtocol: TestModule.ThemeProtocol", swiftOutput);
    }

    [Fact]
    public void Emit_EmitsProxyForProtocolWithSupportedTypes()
    {
        // Adds protocol to both Types (for C# emission) and Protocols (for Swift EveryProtocol).
        // Verifies that both interface AND proxy class are emitted.
        var (csOutput, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
            moduleDecl =>
            {
                var protocol = new ProtocolDecl
                {
                    Name = "CounterProtocol",
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.CounterProtocol"),
                    MangledName = "$s10TestModule15CounterProtocolP",
                    Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(),
                    GenericSignature = null,
                    AssociatedTypes = new List<AssociatedTypeDecl>(),
                    InheritedProtocols = new List<NamedTypeSpec>(),
                    IsClassBound = false,
                    HasSelfRequirement = false,
                    Properties = new List<PropertyDecl>
                    {
                        CreateProtocolProperty("count", "Swift.Int", moduleDecl)
                    },
                    Methods = new List<MethodDecl>(),
                    Subscripts = new List<SubscriptDecl>(),
                    ParentDecl = moduleDecl,
                    ModuleDecl = moduleDecl
                };
                moduleDecl.Protocols.Add(protocol);
                moduleDecl.Types.Add(protocol);
            });

        // C# interface should be emitted
        Assert.Contains("public interface ICounterProtocol", csOutput);

        // C# proxy class should be emitted
        Assert.Contains("CounterProtocolProxy", csOutput);

        // Swift EveryProtocol conformance should be emitted
        Assert.Contains("extension EveryProtocol: TestModule.CounterProtocol", swiftOutput);
    }

    #endregion

    #region Object-pointer collection keys

    [Fact]
    public void Emit_RecordedObjectKey_DeclaresIdentityExportsSetMetadataAndRegistersIt()
    {
        // A collection keyed by an ObjC object pointer gets the key type's own metadata and
        // Hashable conformance from the Set<Key> metadata the wrapper exports; the module
        // initializer registers it against the identity the generated code references.
        var identity = new ObjectKeyIdentity("UIKit.UIApplication.LaunchOptionsKey");
        var (csOutput, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
            preEmitHook: ctx => ctx.RecordObjectKey(identity));

        var symbol = identity.AccessorSymbol("TestModule");
        Assert.Contains($"@_cdecl(\"{symbol}\")", swiftOutput);
        Assert.Contains("Swift.Set<UIKit.UIApplication.LaunchOptionsKey>.self", swiftOutput);

        // Public: a closure parameter's raw collection type names the identity.
        Assert.Contains("public static class __SwiftObjectKeys", csOutput);
        Assert.Contains("public sealed class UIKit_UIApplication_LaunchOptionsKey : global::Swift.Runtime.ISwiftObjectKeyIdentity", csOutput);
        Assert.Contains("internal static extern IntPtr __GetSetMetadata_UIKit_UIApplication_LaunchOptionsKey()", csOutput);
        Assert.Contains($"EntryPoint = \"{symbol}\"", csOutput);
        Assert.Contains(
            "global::Swift.Runtime.SwiftObjectKeys.Register<__SwiftObjectKeys.UIKit_UIApplication_LaunchOptionsKey>(__SwiftObjectKeys.__GetSetMetadata_UIKit_UIApplication_LaunchOptionsKey())",
            csOutput);

        // The registration sits in the initializer, and the holder parses as C#.
        var initializer = csOutput.Substring(csOutput.IndexOf("internal static void Initialize()", StringComparison.Ordinal));
        Assert.True(initializer.IndexOf("SwiftObjectKeys.Register<", StringComparison.Ordinal)
            < initializer.IndexOf("public static class __SwiftObjectKeys", StringComparison.Ordinal));
        var diagnostics = CSharpSyntaxTree.ParseText(csOutput).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void Emit_GenericObjectKeyIdentity_DocumentsItsSwiftTypeAsWellFormedXml()
    {
        // An optional or bound generic element type is named with its generic arguments, whose
        // angle brackets must not leak into the identity's XML doc comment as tags (CS1570).
        var identity = new ObjectKeyIdentity("Swift.Optional<Foundation.NSUUID>");
        var (csOutput, _) = EmitModuleWithDependencies("TestModule", new List<string>(),
            preEmitHook: ctx => ctx.RecordObjectKey(identity));

        Assert.Contains("<c>Swift.Optional&lt;Foundation.NSUUID&gt;</c>", csOutput);
        var options = CSharpParseOptions.Default.WithDocumentationMode(DocumentationMode.Diagnose);
        var xmlDiagnostics = CSharpSyntaxTree.ParseText(csOutput, options).GetDiagnostics()
            .Where(d => d.Id == "CS1570");
        Assert.Empty(xmlDiagnostics);
    }

    [Fact]
    public void Emit_ObjectKeyOnlyInAClosureParameter_IsRecordedFromTheBoundSurface()
    {
        // A closure's parameter types are translated raw, outside any type projection, so the
        // module records the object types its collections spell: the Dictionary key and the Set
        // element hashed, the Dictionary value unhashed.
        var (csOutput, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
            moduleDecl => moduleDecl.Methods.Add(new MethodDecl
            {
                Name = "withKeys",
                MangledName = "$s10TestModule8withKeysyyF",
                MethodType = MethodType.Static,
                IsConstructor = false,
                CSSignature = new List<ArgumentDecl>
                {
                    new()
                    {
                        SwiftTypeSpec = new NamedTypeSpec("Swift.Void"),
                        Name = string.Empty, PrivateName = string.Empty, IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl
                    },
                    new()
                    {
                        SwiftTypeSpec = new ClosureTypeSpec(
                            new TupleTypeSpec(new TypeSpec[]
                            {
                                new NamedTypeSpec("Swift.Dictionary", new NamedTypeSpec("UIKit.UIImage"), new NamedTypeSpec("UIKit.UIColor")),
                                new NamedTypeSpec("Swift.Set", new NamedTypeSpec("UIKit.UIFont")),
                            }),
                            new NamedTypeSpec("Swift.Void")),
                        Name = "body", PrivateName = "body", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl
                    }
                },
                Throws = false,
                IsAsync = false,
                GenericParameters = new List<GenericArgumentDecl>(),
                IsSynthesizedAccessor = false,
                ParentDecl = moduleDecl,
                ModuleDecl = moduleDecl
            }));

        Assert.Contains("public sealed class UIKit_UIImage : global::Swift.Runtime.ISwiftObjectKeyIdentity", csOutput);
        Assert.Contains("public sealed class UIKit_UIFont : global::Swift.Runtime.ISwiftObjectKeyIdentity", csOutput);
        Assert.Contains("public sealed class UIKit_UIColor : global::Swift.Runtime.ISwiftObjectKeyIdentity", csOutput);
        Assert.Contains("Swift.Set<UIKit.UIImage>.self", swiftOutput);
        Assert.Contains("Swift.Set<UIKit.UIFont>.self", swiftOutput);
        Assert.DoesNotContain("Swift.Set<UIKit.UIColor>", swiftOutput);
        Assert.Contains("UIKit.UIColor.self as Any.Type", swiftOutput);
        Assert.Contains("SwiftObjectKeys.RegisterValue<__SwiftObjectKeys.UIKit_UIColor>(", csOutput);
    }

    [Fact]
    public void Emit_RecordedObjectValue_ExportsTheTypesOwnMetadataAndRegistersItWithoutHashable()
    {
        // An array element or dictionary value needs only the element type's metadata: the wrapper
        // exports the type itself (no Set, which would demand a Hashable conformance the type may
        // lack), and the initializer registers it without a witness table.
        var identity = new ObjectKeyIdentity("Foundation.NSUUID");
        var (csOutput, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
            preEmitHook: ctx => ctx.RecordObjectKey(identity, hashed: false));

        var symbol = identity.ValueAccessorSymbol("TestModule");
        Assert.Contains($"@_cdecl(\"{symbol}\")", swiftOutput);
        Assert.Contains("Foundation.NSUUID.self as Any.Type", swiftOutput);
        Assert.DoesNotContain("Swift.Set<Foundation.NSUUID>", swiftOutput);
        Assert.DoesNotContain(identity.AccessorSymbol("TestModule"), swiftOutput);

        Assert.Contains("public sealed class Foundation_NSUUID : global::Swift.Runtime.ISwiftObjectKeyIdentity", csOutput);
        Assert.Contains($"EntryPoint = \"{symbol}\"", csOutput);
        Assert.Contains(
            "global::Swift.Runtime.SwiftObjectKeys.RegisterValue<__SwiftObjectKeys.Foundation_NSUUID>(__SwiftObjectKeys.__GetValueMetadata_Foundation_NSUUID())",
            csOutput);
        Assert.DoesNotContain("SwiftObjectKeys.Register<", csOutput);
        var diagnostics = CSharpSyntaxTree.ParseText(csOutput).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void Emit_RecordedHashedSwiftClass_ExportsItsSetMetadataAndRegistersItsHashableWitness()
    {
        // A Swift class key or set element crosses as its wrapper; the collection hashes it through
        // the class's Hashable witness, which the initializer reads from the Set<Class> metadata the
        // wrapper exports. No carrier identity class is emitted for it.
        var hashedClass = new HashedSwiftClass(new ObjectKeyIdentity("TestModule.Node"), "global::TestModule.Node");
        var (csOutput, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
            preEmitHook: ctx => ctx.RecordHashedSwiftClass(hashedClass));

        var symbol = hashedClass.Identity.AccessorSymbol("TestModule");
        Assert.Contains($"@_cdecl(\"{symbol}\")", swiftOutput);
        Assert.Contains("Swift.Set<TestModule.Node>.self", swiftOutput);
        Assert.Contains($"EntryPoint = \"{symbol}\"", csOutput);
        Assert.Contains(
            $"global::Swift.Runtime.SwiftObjectKeys.RegisterHashableClass<global::TestModule.Node>(__SwiftObjectKeys.{symbol}())",
            csOutput);
        Assert.DoesNotContain("ISwiftObjectKeyIdentity", csOutput);
        var diagnostics = CSharpSyntaxTree.ParseText(csOutput).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void Emit_SwiftClassSetOnlyInAClosureParameter_RegistersTheClassHashable()
    {
        // A closure parameter's set is translated raw, outside any projection: the module still
        // records the Swift class its hashed slot names, guarded by the member's floor.
        var (csOutput, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
            moduleDecl => moduleDecl.Methods.Add(ObjectKeyMethod(moduleDecl, "withNodes",
                new ClosureTypeSpec(new TupleTypeSpec(new TypeSpec[]
                {
                    new NamedTypeSpec("Swift.Set", new NamedTypeSpec("TestModule.Node")),
                }), new NamedTypeSpec("Swift.Void")),
                Introduced("iOS", "16.0"))),
            registerModuleTypes: module =>
            {
                var nodeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Node");
                module.RegisterType(nodeName, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Node"),
                    SwiftTypeName = nodeName,
                    MetadataAccessor = "$s10TestModule4NodeCMa",
                    Flags = TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Class,
                });
            });

        var symbol = new ObjectKeyIdentity("TestModule.Node").AccessorSymbol("TestModule");
        var start = swiftOutput.IndexOf($"@_cdecl(\"{symbol}\")", StringComparison.Ordinal);
        Assert.True(start >= 0, "no Set metadata accessor for TestModule.Node");
        var accessor = swiftOutput.Substring(start, swiftOutput.IndexOf("\n}", start, StringComparison.Ordinal) - start);
        Assert.Contains("if #available(iOS 16.0, macCatalyst 16.0, *) {", accessor);
        Assert.Contains("Swift.Set<TestModule.Node>.self", accessor);
        Assert.Contains("SwiftObjectKeys.RegisterHashableClass<global::TestModule.Node>(", csOutput);
    }

    [Fact]
    public void Emit_HashedClassWhoseWrapperIsNotDeclared_IsNotRegistered()
    {
        // Registering a witness for a class with no C# wrapper would not compile: one the run skipped,
        // and one it never declared (nested in an underscore-suppressed type, which records only the
        // parent). A declared class the run emitted and another module's class are registered.
        string csOutput, swiftOutput;
        try
        {
            (csOutput, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
                m =>
                {
                    ReportCollector.Start(m);
                    var hidden = TestClassDecl(m, "TestModule._Hidden");
                    hidden.Types.Add(TestClassDecl(m, "TestModule._Hidden.Key", parent: hidden));
                    m.Types.Add(hidden);
                    var skipped = TestClassDecl(m, "TestModule.Skipped");
                    m.Types.Add(skipped);
                    ReportCollector.RecordTypeSkipped(skipped, SkipReason.UnsupportedType, "test");
                    m.Types.Add(TestClassDecl(m, "TestModule.Node"));
                    ReportCollector.RecordTypeEmitted(m.Types[^1]);
                },
                preEmitHook: ctx =>
                {
                    ctx.SetUnderscoreSuppressedNames(new HashSet<string> { "TestModule._Hidden" });
                    foreach (var name in new[] { "TestModule.Skipped", "TestModule.Node", "TestModule._Hidden.Key", "OtherModule.Node" })
                        ctx.RecordHashedSwiftClass(new HashedSwiftClass(new ObjectKeyIdentity(name), "global::" + name));
                });
        }
        finally
        {
            ReportCollector.Reset();
        }

        Assert.Contains("RegisterHashableClass<global::TestModule.Node>", csOutput);
        Assert.Contains("RegisterHashableClass<global::OtherModule.Node>", csOutput);
        Assert.DoesNotContain("TestModule.Skipped", csOutput);
        Assert.DoesNotContain("TestModule._Hidden.Key", csOutput);
        Assert.DoesNotContain("Swift.Set<TestModule.Skipped>", swiftOutput);
        Assert.DoesNotContain("Swift.Set<TestModule._Hidden.Key>", swiftOutput);
    }

    [Fact]
    public void Emit_BoundGenericHashedClass_IsRegisteredOnlyWhenEveryTypeItNamesIsDeclared()
    {
        // Box<Item> and Box<Skipped> are classes of their own, each registered for its instantiation.
        // The wrapper spelling names the argument too, so an instantiation over a class the run
        // skipped would not compile and is left out.
        string csOutput, swiftOutput;
        try
        {
            (csOutput, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
                m =>
                {
                    ReportCollector.Start(m);
                    foreach (var name in new[] { "TestModule.Box", "TestModule.Item" })
                    {
                        m.Types.Add(TestClassDecl(m, name));
                        ReportCollector.RecordTypeEmitted(m.Types[^1]);
                    }
                    var skipped = TestClassDecl(m, "TestModule.Skipped");
                    m.Types.Add(skipped);
                    ReportCollector.RecordTypeSkipped(skipped, SkipReason.UnsupportedType, "test");
                },
                preEmitHook: ctx =>
                {
                    foreach (var argument in new[] { "Item", "Skipped" })
                    {
                        var spec = new NamedTypeSpec("TestModule.Box", new NamedTypeSpec("TestModule." + argument));
                        ctx.RecordHashedSwiftClass(HashedSwiftClass.For(spec, $"global::TestModule.Box<global::TestModule.{argument}>")!);
                    }
                });
        }
        finally
        {
            ReportCollector.Reset();
        }

        Assert.Contains("RegisterHashableClass<global::TestModule.Box<global::TestModule.Item>>", csOutput);
        Assert.Contains("Swift.Set<TestModule.Box<TestModule.Item>>.self", swiftOutput);
        Assert.DoesNotContain("TestModule.Skipped", csOutput);
        Assert.DoesNotContain("Swift.Set<TestModule.Box<TestModule.Skipped>>", swiftOutput);
    }

    [Fact]
    public void Emit_HashedClassSpelledUnderItsUmbrellaModule_IsJudgedByItsDeclaringModule()
    {
        // The type spec names a re-exported class by its umbrella module, while the run records
        // skips and emissions under the declaring module.
        string csOutput;
        try
        {
            (csOutput, _) = EmitModuleWithDependencies("RealityKit", new List<string>(),
                m =>
                {
                    ReportCollector.Start(m);
                    var skipped = TestClassDecl(m, "RealityFoundation.Withdrawn");
                    m.Types.Add(skipped);
                    ReportCollector.RecordTypeSkipped(skipped, SkipReason.UnsupportedType, "test");
                    var hidden = TestClassDecl(m, "RealityFoundation._Hidden");
                    hidden.Types.Add(TestClassDecl(m, "RealityFoundation._Hidden.Key", parent: hidden));
                    m.Types.Add(hidden);
                    m.Types.Add(TestClassDecl(m, "RealityFoundation.Kept"));
                    ReportCollector.RecordTypeEmitted(m.Types[^1]);
                },
                preEmitHook: ctx =>
                {
                    ctx.SetUnderscoreSuppressedNames(new HashSet<string> { "RealityFoundation._Hidden" });
                    foreach (var name in new[] { "Withdrawn", "_Hidden.Key", "Kept" })
                        ctx.RecordHashedSwiftClass(new HashedSwiftClass(
                            new ObjectKeyIdentity("RealityKit." + name), "global::RealityFoundation." + name));
                });
        }
        finally
        {
            ReportCollector.Reset();
        }

        Assert.Contains("RegisterHashableClass<global::RealityFoundation.Kept>", csOutput);
        Assert.DoesNotContain("RegisterHashableClass<global::RealityFoundation.Withdrawn>", csOutput);
        Assert.DoesNotContain("RegisterHashableClass<global::RealityFoundation._Hidden.Key>", csOutput);
    }

    private static ClassDecl TestClassDecl(ModuleDecl m, string moduleQualifiedName, BaseDecl parent = null) => new()
    {
        Name = moduleQualifiedName.Substring(moduleQualifiedName.LastIndexOf('.') + 1),
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(moduleQualifiedName),
        MangledName = "$s10TestModule1XC",
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = new List<TypeDecl>(),
        Operators = new List<OperatorDecl>(),
        Subscripts = new List<SubscriptDecl>(),
        GenericParameters = new List<GenericArgumentDecl>(),
        Conformances = new List<TypeConformance>(),
        ParentDecl = parent ?? m,
        ModuleDecl = m,
    };

    [Fact]
    public void Emit_SetOfAnInternalClass_ExportsNoAccessor()
    {
        // The scan reads members the module does not bind. One naming an internal class must not
        // put that class in a wrapper accessor: the wrapper cannot spell it.
        var (csOutput, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
            moduleDecl =>
            {
                moduleDecl.InternalTypeNames = new HashSet<string> { "Hidden", "TestModule.Hidden" };
                moduleDecl.Methods.Add(ObjectKeyMethod(moduleDecl, "inlinableTake",
                    new NamedTypeSpec("Swift.Set", new NamedTypeSpec("TestModule.Hidden"))));
            },
            registerModuleTypes: module =>
            {
                var hiddenName = SwiftTypeName.FromModuleQualifiedName("TestModule.Hidden");
                module.RegisterType(hiddenName, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Hidden"),
                    SwiftTypeName = hiddenName,
                    MetadataAccessor = "$s10TestModule6HiddenCMa",
                    Flags = TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Class,
                });
            });

        Assert.DoesNotContain("TestModule.Hidden", swiftOutput);
        Assert.DoesNotContain("RegisterHashableClass", csOutput);
    }

    [Fact]
    public void Emit_ObjectValueNamedOnlyByAGatedMember_GuardsItsAccessor()
    {
        // The element accessor takes the same floor as a key's: a member floored at iOS 16 that is the
        // only one naming the element type guards the accessor at that floor.
        var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(), moduleDecl =>
            moduleDecl.Methods.Add(ObjectKeyMethod(moduleDecl, "gatedList",
                new NamedTypeSpec("Swift.Array", new NamedTypeSpec("UIKit.UIFont")), Introduced("iOS", "16.0"))));

        var symbol = new ObjectKeyIdentity("UIKit.UIFont").ValueAccessorSymbol("TestModule");
        var start = swiftOutput.IndexOf($"@_cdecl(\"{symbol}\")", StringComparison.Ordinal);
        Assert.True(start >= 0, "no element accessor for UIKit.UIFont");
        var accessor = swiftOutput.Substring(start, swiftOutput.IndexOf("\n}", start, StringComparison.Ordinal) - start);
        Assert.Contains("if #available(iOS 16.0, macCatalyst 16.0, *) {", accessor);
        Assert.Contains("UIKit.UIFont.self", accessor);
    }

    private static MethodDecl ObjectKeyMethod(ModuleDecl moduleDecl, string name, TypeSpec parameterType,
        params AvailabilityAnnotation[] availability) => new()
    {
        Name = name,
        MangledName = $"$s10TestModule{name.Length}{name}yyF",
        MethodType = MethodType.Static,
        IsConstructor = false,
        CSSignature = new List<ArgumentDecl>
        {
            new()
            {
                SwiftTypeSpec = new NamedTypeSpec("Swift.Void"),
                Name = string.Empty, PrivateName = string.Empty, IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl
            },
            new()
            {
                SwiftTypeSpec = parameterType,
                Name = "value", PrivateName = "value", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl
            }
        },
        Throws = false,
        IsAsync = false,
        GenericParameters = new List<GenericArgumentDecl>(),
        IsSynthesizedAccessor = false,
        AvailabilityAnnotations = availability.Length == 0 ? null : availability.ToList(),
        ParentDecl = moduleDecl,
        ModuleDecl = moduleDecl
    };

    private static AvailabilityAnnotation Introduced(string platform, string version)
        => new(platform, version, null, null, false, false, null, null);

    private static string ObjectKeyAccessor(string swiftOutput, string swiftKeyType)
    {
        var symbol = new ObjectKeyIdentity(swiftKeyType).AccessorSymbol("TestModule");
        var start = swiftOutput.IndexOf($"@_cdecl(\"{symbol}\")", StringComparison.Ordinal);
        Assert.True(start >= 0, $"no accessor for {swiftKeyType}");
        var end = swiftOutput.IndexOf("\n}", start, StringComparison.Ordinal);
        return swiftOutput.Substring(start, end - start);
    }

    [Fact]
    public void Emit_ObjectKeyNamedOnlyByGatedMembers_GuardsItsAccessorAtTheMostPermissiveFloor()
    {
        // A key type newer than the deployment target has weak-imported metadata. Its accessor may
        // reference the type only where a member that names it is available: per platform the lowest
        // floor of those members, no floor on a platform one of them leaves unconstrained, and no
        // guard at all once one member has no floor.
        var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(), moduleDecl =>
        {
            var fontSet = new NamedTypeSpec("Swift.Set", new NamedTypeSpec("UIKit.UIFont"));
            moduleDecl.Methods.Add(ObjectKeyMethod(moduleDecl, "newest", fontSet, Introduced("iOS", "17.0"), Introduced("macOS", "14.0")));
            moduleDecl.Methods.Add(ObjectKeyMethod(moduleDecl, "newer", fontSet, Introduced("iOS", "16.0")));

            var imageSet = new NamedTypeSpec("Swift.Set", new NamedTypeSpec("UIKit.UIImage"));
            moduleDecl.Methods.Add(ObjectKeyMethod(moduleDecl, "gated", imageSet, Introduced("iOS", "16.0")));
            moduleDecl.Methods.Add(ObjectKeyMethod(moduleDecl, "ungated", imageSet));

            // Catalyst tracks iOS: an iOS-only floor still floors Catalyst against a Catalyst-only sibling.
            var colorSet = new NamedTypeSpec("Swift.Set", new NamedTypeSpec("UIKit.UIColor"));
            moduleDecl.Methods.Add(ObjectKeyMethod(moduleDecl, "iosOnly", colorSet, Introduced("iOS", "16.0")));
            moduleDecl.Methods.Add(ObjectKeyMethod(moduleDecl, "catalystOnly", colorSet, Introduced("macCatalyst", "17.0")));
        });

        var font = ObjectKeyAccessor(swiftOutput, "UIKit.UIFont");
        Assert.Contains("if #available(iOS 16.0, macCatalyst 16.0, *) {", font);
        Assert.DoesNotContain("macOS", font);
        Assert.Contains("return nil", font);

        var color = ObjectKeyAccessor(swiftOutput, "UIKit.UIColor");
        Assert.Contains("if #available(macCatalyst 16.0, *) {", color);

        var image = ObjectKeyAccessor(swiftOutput, "UIKit.UIImage");
        Assert.DoesNotContain("#available", image);
        Assert.Contains("Swift.Set<UIKit.UIImage>.self", image);
    }

    [Fact]
    public void Emit_ObjectKeyInANestedTypesGenericArgument_IsRecordedFromTheBoundSurface()
    {
        // `Outer<Int>.Inner<[NSUUID: Int]>`: the key sits in the inner link's generic arguments,
        // which the raw translator renders, so the scan must reach it too.
        var (csOutput, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(), moduleDecl =>
        {
            var nested = new NamedTypeSpec("TestModule.Outer", new NamedTypeSpec("Swift.Int"))
            {
                InnerType = new NamedTypeSpec("Inner",
                    new NamedTypeSpec("Swift.Dictionary", new NamedTypeSpec("Foundation.NSUUID"), new NamedTypeSpec("Swift.Int"))),
            };
            moduleDecl.Methods.Add(ObjectKeyMethod(moduleDecl, "nested", nested));
        });

        Assert.Contains("public sealed class Foundation_NSUUID : global::Swift.Runtime.ISwiftObjectKeyIdentity", csOutput);
        Assert.Contains("Swift.Set<Foundation.NSUUID>.self", swiftOutput);
    }

    [Fact]
    public void Emit_AHashedUseAddedToAnElementType_KeepsEveryExportTheElementOnlyModuleHad()
    {
        // An older SDK's module holds NSUUID only as an array element ([NSUUID]); a newer SDK adds a
        // method returning Set<NSUUID>. The newer wrapper must still export the value accessor the
        // older copy's assembly binds, or the package merge (each newer copy exports every symbol an
        // older one did) refuses an additive API change.
        var identity = new ObjectKeyIdentity("Foundation.NSUUID");
        var (_, older) = EmitModuleWithDependencies("TestModule", new List<string>(),
            preEmitHook: ctx => ctx.RecordObjectKey(identity, hashed: false));
        var (newerCs, newer) = EmitModuleWithDependencies("TestModule", new List<string>(),
            preEmitHook: ctx =>
            {
                ctx.RecordObjectKey(identity, hashed: false);
                ctx.RecordObjectKey(identity, hashed: true);
            });

        static HashSet<string> Exports(string swift) =>
            System.Text.RegularExpressions.Regex.Matches(swift, "@_cdecl\\(\"([^\"]+)\"\\)").Select(m => m.Groups[1].Value).ToHashSet();
        var missing = Exports(older).Except(Exports(newer)).ToList();
        Assert.True(missing.Count == 0, "the newer wrapper lacks " + string.Join(", ", missing));
        Assert.Contains($"@_cdecl(\"{identity.ValueAccessorSymbol("TestModule")}\")", newer);
        Assert.Contains($"@_cdecl(\"{identity.AccessorSymbol("TestModule")}\")", newer);
        // The newer copy registers the type from its Set metadata, which carries the Hashable witness.
        Assert.Contains($"EntryPoint = \"{identity.AccessorSymbol("TestModule")}\"", newerCs);
    }

    [Fact]
    public void Emit_NoObjectKeys_EmitsNoHolder()
    {
        var (csOutput, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>());

        Assert.DoesNotContain("__SwiftObjectKeys", csOutput);
        Assert.DoesNotContain("SBW_GetObjectKeySetMetadata_", swiftOutput);
    }

    #endregion

    #region Payload Construction Semantics Registration (Finding 11)

    [Fact]
    public void Emit_RegistersRecordedPayloadSemantics_InModuleInitializer()
    {
        // Finding 11: each emitted ISwiftObject type's declared PayloadConstructionSemantics is
        // recorded on the emission context during type emission, and ModuleHandler turns each
        // recorded entry into a SwiftMarshal.RegisterPayloadSemantics(typeof(T), ...) call in the
        // module initializer — so the unconstrained marshal seam resolves the by-Type contract from
        // a seeded cache instead of the reflection backstop at runtime. Both the typeof argument and
        // the literal enum value must round-trip through the register loop.
        var (csOutput, _) = EmitModuleWithDependencies("TestModule", new List<string>(),
            preEmitHook: ctx =>
            {
                ctx.RecordPayloadSemantics("TestModule.Widget", Swift.Runtime.PayloadConstructionSemantics.Adopt);
                ctx.RecordPayloadSemantics("TestModule.Buffer", Swift.Runtime.PayloadConstructionSemantics.Copy);
            });

        Assert.Contains(
            "RegisterPayloadSemantics(typeof(TestModule.Widget), global::Swift.Runtime.PayloadConstructionSemantics.Adopt)",
            csOutput);
        Assert.Contains(
            "RegisterPayloadSemantics(typeof(TestModule.Buffer), global::Swift.Runtime.PayloadConstructionSemantics.Copy)",
            csOutput);
    }

    [Fact]
    public void Emit_AssertsRuntimeContractVersion_TiedToPackageMinor()
    {
        // The emitted handshake epoch is DERIVED from the single-sourced package version
        // (major*1000 + minor), not a hand-maintained literal — so the binding's load-time epoch,
        // the runtime's RuntimeContract.Version, and the bounded NuGet range cannot silently drift
        // apart. This guard ties all three to one parse of one source. (Before deriving, the literal
        // was 2 while epoch("0.0.0-dev") is 0 — i.e. this assertion was RED with the old hand const.)
        var expectedEpoch = RuntimeVersionRange.Epoch(BindingProjectEmitter.DefaultSwiftRuntimeVersion);

        var (csOutput, _) = EmitModuleWithDependencies("TestModule", new List<string>());

        Assert.Contains($"global::Swift.Runtime.RuntimeContract.AssertCompatible({expectedEpoch})", csOutput);
        Assert.Equal(expectedEpoch, ModuleHandler.EmittedRuntimeContractVersion);

        // Cross-side lockstep: the generator's emitted epoch and the runtime's own derived epoch are
        // both single-sourced from the same package version, so they must agree at every build (both
        // 0 in dev, both the minor at a release).
        Assert.Equal(Swift.Runtime.RuntimeContract.Version, ModuleHandler.EmittedRuntimeContractVersion);

        // The two epoch parsers (generator-side RuntimeVersionRange.Epoch, runtime-side
        // RuntimeContract.ParseEpoch — necessarily duplicated since the runtime can't reference
        // generator code) must map identically, or the lockstep above could pass in dev yet diverge
        // at a release version.
        foreach (var v in new[] { "0.0.0-dev", "0.15.3", "0.16.0", "0.16.0-preview.1", "1.0.0", "1.15.0", "x.8.0" })
            Assert.Equal(RuntimeVersionRange.Epoch(v), Swift.Runtime.RuntimeContract.ParseEpoch(v));
    }

    [Fact]
    public void Emit_RuntimeContractEpoch_FollowsTargetedRuntime_NotBakedDefault()
    {
        // When a binding pins an OLDER runtime via --swift-runtime-version, its bounded NuGet
        // range follows that pin — but the load-time handshake epoch must follow it TOO, or restore
        // succeeds against the pinned runtime while [ModuleInitializer] hard-aborts at load (the
        // asserted epoch sitting above the older runtime's supported window). Program.cs derives the
        // pin's epoch into ModuleEmissionContext.RuntimeContractEpoch; emission must honor it over the
        // baked default. Here we inject a distinct epoch to stand in for the pin.
        var defaultEpoch = RuntimeVersionRange.Epoch(BindingProjectEmitter.DefaultSwiftRuntimeVersion);
        var pinnedEpoch = RuntimeVersionRange.Epoch("0.16.0"); // 16 — chosen distinct from the dev default (0).
        Assert.NotEqual(defaultEpoch, pinnedEpoch);

        var (csOutput, _) = EmitModuleWithDependencies(
            "TestModule",
            new List<string>(),
            preEmitHook: ctx => ctx.RuntimeContractEpoch = pinnedEpoch);

        Assert.Contains($"global::Swift.Runtime.RuntimeContract.AssertCompatible({pinnedEpoch})", csOutput);
        // The baked default is fully overridden — the pinned epoch is the only one emitted.
        Assert.DoesNotContain($"AssertCompatible({defaultEpoch})", csOutput);
    }

    #endregion

    #region Conformance Registration Concrete-Literal Guard

    [Fact]
    public void Emit_OpenGenericConformanceType_FailsClosedRatherThanEmittingMonoUnsafeRegistration()
    {
        // Mono-safety invariant: the module initializer's RegisterConformanceFactory<TType, …> and
        // RegisterWitnessTable<TType, …> both invoke a static-virtual on TType, which crashes the
        // Mono JIT when TType is an OPEN generic. The conformance recorder skips open-generic types,
        // so an open-generic TType reaching the emit loop is a recorder regression. Emission must
        // fail closed at generation time rather than ship a binding that crashes the consumer.
        var ex = Assert.Throws<InvalidOperationException>(() =>
            EmitModuleWithDependencies(
                "TestModule",
                new List<string>(),
                preEmitHook: ctx => ctx.RecordConformance("Box<T>", "IFoo")));

        Assert.Contains("Box<T>", ex.Message);
        Assert.Contains("concrete-literal", ex.Message);
    }

    [Fact]
    public void Emit_ConcreteTypeConformingToClosedGenericInterface_EmitsRegistrationWithoutThrowing()
    {
        // The guard is on the TType (left) operand ONLY. A concrete type conforming to a CLOSED
        // generic protocol interface (e.g. Codec.Encoding : IEquatable<Codec.Encoding>) is fully
        // Mono-safe — the static-virtual dispatches on the concrete Codec.Encoding — and must not be
        // rejected just because the protocol operand contains a '<'.
        var (csOutput, _) = EmitModuleWithDependencies(
            "TestModule",
            new List<string>(),
            preEmitHook: ctx => ctx.RecordConformance(
                "Codec.Encoding",
                "global::System.IEquatable<Codec.Encoding>"));

        Assert.Contains(
            "RegisterConformanceFactory<Codec.Encoding, global::System.IEquatable<Codec.Encoding>>()",
            csOutput);
    }

    #endregion

    #region Module-Init Availability Gating

    // A type whose Swift @available floor exceeds the running OS aborts UNCATCHABLY on Mono when
    // the module initializer forces its closed generic method context / metadata warmup at launch
    // (mini_init_method_rgctx → mini_instantiate_gshared_info → abort) — the surrounding try/catch
    // only intercepts managed exceptions. So each per-type eager registration is wrapped in a
    // POSITIVE availability check; below the floor the registration is simply skipped and the type
    // resolves lazily (throwing a catchable PlatformNotSupportedException via the member guard) on
    // a new-enough OS. Ungated types are unchanged (zero blast radius).

    private static string LineContaining(string output, string needle) =>
        output.Split('\n').Select(l => l.TrimEnd('\r')).FirstOrDefault(l => l.Contains(needle));

    [Theory]
    [InlineData("&&", OperatorKind.Binary)]
    [InlineData("||", OperatorKind.Binary)]
    [InlineData("!", OperatorKind.Unary)]
    public void Emit_ModuleLevelOperator_RecordsAMemberRow(string symbol, OperatorKind kind)
    {
        // An operator function declared at module level has no C# home (C# declares an operator in
        // one of its operand types, and cannot overload && or || at all). It used to fall out of the
        // model with no row; it must be reported.
        BindingReport report;
        try
        {
            EmitModuleWithDependencies("TestModule", new List<string>(), customizeModule: m =>
            {
                var method = new MethodDecl
                {
                    Name = symbol,
                    MangledName = "$s10TestModule2aaoiyS2b_SbtF",
                    MethodType = MethodType.Static,
                    IsConstructor = false,
                    CSSignature = new List<ArgumentDecl>(),
                    GenericParameters = new List<GenericArgumentDecl>(),
                    ParentDecl = m,
                    ModuleDecl = m,
                    Throws = false,
                    IsAsync = false,
                    IsSynthesizedAccessor = false,
                };
                m.Operators.Add(new OperatorDecl
                {
                    Name = symbol,
                    OperatorSymbol = symbol,
                    Kind = kind,
                    IsPrefix = kind == OperatorKind.Unary,
                    UnderlyingMethod = method,
                    ParentDecl = m,
                    ModuleDecl = m,
                });
                ReportCollector.Start(m);
            });
            report = ReportCollector.Complete();
        }
        finally
        {
            ReportCollector.Reset();
        }

        var row = Assert.Single(report.SkippedItems, i => i.Name == symbol);
        Assert.Equal(BindingItemKind.Operator, row.Kind);
        Assert.Equal(SkipReason.UnsupportedSignature, row.Reason);
        Assert.Contains("module-level operator", row.Details);
        // The skipped operator is one of the module's members, so coverage cannot read 100%.
        Assert.True(report.TotalMembers >= report.EmittedMembers + 1);
    }

    /// <summary>
    /// A public module-level variable has no C# home, so it is not bound; it must still be reported,
    /// and one isolated to a global actor says so, since reading it from outside that actor is an
    /// <c>await</c>. Before, every module-level variable fell out of the binding with no row. An
    /// internal one stays out of the report.
    /// </summary>
    [Fact]
    public void Emit_ModuleLevelVariable_RecordsAMemberRowNamingItsIsolation()
    {
        BindingReport report;
        try
        {
            EmitModuleWithDependencies("TestModule", new List<string>(), customizeModule: m =>
            {
                PropertyDecl Variable(string name, bool isolated, bool mainActor = false, bool isInternal = false, bool nonisolated = false) => new()
                {
                    Name = name,
                    IsStatic = false,
                    HasStorage = true,
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
                    Accessors = new List<AccessorDecl>(),
                    IsActorIsolated = isolated,
                    IsMainActorIsolated = mainActor,
                    IsNonisolated = nonisolated,
                    IsModuleInternal = isInternal,
                    ParentDecl = m,
                    ModuleDecl = m,
                };
                m.Properties.Add(Variable("sharedLevel", isolated: true));
                m.Properties.Add(Variable("mainLevel", isolated: true, mainActor: true));
                m.Properties.Add(Variable("plainSeed", isolated: false));
                m.Properties.Add(Variable("freeSeed", isolated: false, nonisolated: true));
                m.Properties.Add(Variable("hiddenSeed", isolated: false, isInternal: true));
                ReportCollector.Start(m);
            });
            report = ReportCollector.Complete();
        }
        finally
        {
            ReportCollector.Reset();
        }

        var isolated = Assert.Single(report.SkippedItems, i => i.Name == "sharedLevel");
        Assert.Equal(BindingItemKind.Property, isolated.Kind);
        Assert.Equal(SkipReason.MissingHandler, isolated.Reason);
        Assert.Contains("global actor", isolated.Details);
        Assert.Contains("main actor", Assert.Single(report.SkippedItems, i => i.Name == "mainLevel").Details);
        var plain = Assert.Single(report.SkippedItems, i => i.Name == "plainSeed");
        Assert.Contains("module-level variable", plain.Details);
        Assert.DoesNotContain("actor", plain.Details);
        Assert.Contains("nonisolated", Assert.Single(report.SkippedItems, i => i.Name == "freeSeed").Details);
        Assert.DoesNotContain(report.SkippedItems, i => i.Name == "hiddenSeed");
    }

    [Fact]
    public void Emit_GatedSwiftObjectType_WrapsFactoryRegistrationInAvailabilityGuard()
    {
        var (csOutput, _) = EmitModuleWithDependencies(
            "TestModule",
            new List<string>(),
            preEmitHook: ctx => ctx.RecordSwiftObjectType(
                "TestModule.FutureGatedType",
                new List<AvailabilityAnnotation>
                {
                    new("iOS", "99.0", null, null, false, false, null, null)
                }));

        var line = LineContaining(csOutput, "RegisterSwiftObjectFactory<TestModule.FutureGatedType>");
        Assert.NotNull(line);
        // The eager factory + metadata warmup runs only when the iOS 99 floor is satisfied.
        Assert.Contains("if (", line);
        Assert.Contains("!global::System.OperatingSystem.IsOSPlatformVersionAtLeast(\"ios\", 99, 0)", line);
        // The metadata warmup is inside the same guarded line — not left eager.
        Assert.Contains("SwiftObjectHelper<TestModule.FutureGatedType>.GetTypeMetadata()", line);
    }

    [Fact]
    public void Emit_UngatedSwiftObjectType_EmitsFactoryRegistrationWithoutGuard()
    {
        var (csOutput, _) = EmitModuleWithDependencies(
            "TestModule",
            new List<string>(),
            preEmitHook: ctx => ctx.RecordSwiftObjectType("TestModule.PlainType"));

        var line = LineContaining(csOutput, "RegisterSwiftObjectFactory<TestModule.PlainType>");
        Assert.NotNull(line);
        // No availability floor → no guard wrapping the registration.
        Assert.DoesNotContain("IsOSPlatformVersionAtLeast", line);
        Assert.DoesNotContain("if (", line);
        // Not a class: nothing maps a Swift class to it.
        Assert.DoesNotContain("RegisterSwiftClass", csOutput);
    }

    [Fact]
    public void Emit_ClassType_MapsItsSwiftClassAfterFactoryAndMetadataInTheSameGuardedTry()
    {
        // A class wrapper also registers as the binding of its Swift class, so a Base-typed return
        // holding an instance of it arrives as this wrapper. The mapping reads the metadata the same
        // line just cached and needs the factory just registered, so it must come after both, inside
        // the same try (a failed warmup leaves the class unmapped) and the same availability guard.
        var (csOutput, _) = EmitModuleWithDependencies(
            "TestModule",
            new List<string>(),
            preEmitHook: ctx =>
            {
                ctx.RecordSwiftObjectType(
                    "TestModule.FutureWidget",
                    new List<AvailabilityAnnotation>
                    {
                        new("iOS", "99.0", null, null, false, false, null, null)
                    });
                ctx.RecordSwiftClassType("TestModule.FutureWidget");
            });

        var line = LineContaining(csOutput, "RegisterSwiftClass(typeof(TestModule.FutureWidget))");
        Assert.NotNull(line);
        Assert.Contains("!global::System.OperatingSystem.IsOSPlatformVersionAtLeast(\"ios\", 99, 0)", line);
        var factory = line.IndexOf("RegisterSwiftObjectFactory<TestModule.FutureWidget>()", StringComparison.Ordinal);
        var metadata = line.IndexOf("SwiftObjectHelper<TestModule.FutureWidget>.GetTypeMetadata()", StringComparison.Ordinal);
        var mapping = line.IndexOf("RegisterSwiftClass(typeof(TestModule.FutureWidget))", StringComparison.Ordinal);
        Assert.True(factory >= 0 && metadata > factory && mapping > metadata,
            "the class mapping must follow the factory and metadata registrations it reads");
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(line, @"try \{").Cast<object>());
    }

    [Fact]
    public void Emit_GatedConformance_WrapsConformanceAndWitnessRegistrationsInGuard()
    {
        var (csOutput, _) = EmitModuleWithDependencies(
            "TestModule",
            new List<string>(),
            preEmitHook: ctx => ctx.RecordConformance(
                "TestModule.GatedConformer",
                "ITestProto",
                new List<AvailabilityAnnotation>
                {
                    new("iOS", "99.0", null, null, false, false, null, null)
                }));

        // BOTH conformance registration channels (factory + witness table) invoke a static-virtual
        // on the conforming type; each must be gated so a below-floor launch can't abort.
        var factoryLine = LineContaining(csOutput, "RegisterConformanceFactory<TestModule.GatedConformer, ITestProto>");
        Assert.NotNull(factoryLine);
        Assert.Contains("!global::System.OperatingSystem.IsOSPlatformVersionAtLeast(\"ios\", 99, 0)", factoryLine);

        var witnessLine = LineContaining(csOutput, "RegisterWitnessTable<TestModule.GatedConformer, ITestProto>");
        Assert.NotNull(witnessLine);
        Assert.Contains("!global::System.OperatingSystem.IsOSPlatformVersionAtLeast(\"ios\", 99, 0)", witnessLine);
    }

    [Fact]
    public void Emit_UngatedConformance_EmitsRegistrationsWithoutGuard()
    {
        var (csOutput, _) = EmitModuleWithDependencies(
            "TestModule",
            new List<string>(),
            preEmitHook: ctx => ctx.RecordConformance("TestModule.PlainConformer", "ITestProto"));

        var factoryLine = LineContaining(csOutput, "RegisterConformanceFactory<TestModule.PlainConformer, ITestProto>");
        Assert.NotNull(factoryLine);
        Assert.DoesNotContain("IsOSPlatformVersionAtLeast", factoryLine);

        var witnessLine = LineContaining(csOutput, "RegisterWitnessTable<TestModule.PlainConformer, ITestProto>");
        Assert.NotNull(witnessLine);
        Assert.DoesNotContain("IsOSPlatformVersionAtLeast", witnessLine);
    }

    #endregion

    #region Namespace Emission Tests

    [Fact]
    public void Emit_ModuleInitializerRegistersResolverAndChecksRuntimeContract()
    {
        var (csOutput, _) = EmitModuleWithDependencies("TestModule", new List<string>());

        Assert.Contains("namespace TestModule", csOutput);

        Assert.Contains("internal static class __SwiftFrameworkResolver_TestModule", csOutput);

        Assert.Contains("[global::System.Runtime.CompilerServices.ModuleInitializer]", csOutput);

        Assert.Contains("SwiftFrameworkResolver.RegisterForAssembly", csOutput);

        Assert.Contains("SwiftFrameworkResolver.RegisterForAssembly", csOutput);
        Assert.DoesNotContain("NativeLibrary.SetDllImportResolver", csOutput);

        Assert.Contains("global::Swift.Runtime.SwiftFrameworkResolver", csOutput);

        Assert.Contains("typeof(__SwiftFrameworkResolver_TestModule).Assembly", csOutput);

        Assert.Contains("#pragma warning disable CA2255", csOutput);
        Assert.Contains("#pragma warning restore CA2255", csOutput);

        Assert.Contains("global::Swift.Runtime.RuntimeContract.AssertCompatible(", csOutput);
    }

    [Fact]
    public void Emit_UsesCustomNamespacePattern()
    {
        var namespaceResolver = new NamespacePatternResolver("{Module}Bindings");
        var (csOutput, _) = EmitModuleWithDependencies("TestModule", new List<string>(), namespaceResolver: namespaceResolver);

        Assert.Contains("namespace TestModuleBindings", csOutput);
    }

    [Fact]
    public void Emit_UsesFrameworkPlaceholderInNamespacePattern()
    {
        var namespaceResolver = new NamespacePatternResolver("Acme.{Framework}", frameworkName: "MyKit");
        var (csOutput, _) = EmitModuleWithDependencies("TestModule", new List<string>(), namespaceResolver: namespaceResolver);

        Assert.Contains("namespace Acme.MyKit", csOutput);
    }

    [Fact]
    public void Emit_RemappedNamespace_ErrorRegistryHelperEmittedUnderResolvedNamespace()
    {
        // Pipeline-level lock for the StoreKit2 regression: ModuleHandler.Emit must
        // populate ModuleEmissionContext.ResolvedNamespace BEFORE invoking
        // ErrorRegistryHelperEmitter.EmitCSharpRegistryIfNeeded. A future refactor
        // that reorders those steps would leave ResolvedNamespace null at the read
        // site, and the helper would fall back to the raw Swift module name —
        // emitting a global::StoreKit._SbwModuleErrorRegistry_StoreKit path that
        // does not resolve to any C# namespace in the consumer csproj.
        //
        // The Swift module name "StoreKit" mirrors the production trigger (StoreKit2
        // csproj sets NamespacePattern="StoreKit2" for Swift module "StoreKit").
        var namespaceResolver = new NamespacePatternResolver("StoreKit2");
        var (csOutput, _) = EmitModuleWithDependencies(
            "StoreKit",
            new List<string>(),
            namespaceResolver: namespaceResolver,
            preEmitHook: ctx => ctx.RegisterErrorTypeId("StoreKit.SKError"));

        // Helper class is emitted inside the resolved C# namespace.
        Assert.Contains("namespace StoreKit2", csOutput);
        Assert.Contains("_SbwModuleErrorRegistry_StoreKit", csOutput);

        // The registered error type is rebased to the resolved namespace.
        Assert.Contains("global::StoreKit2.SKError", csOutput);

        // No stale Swift-module-qualified path leaks into the dispatch body — those
        // would fail to compile in the consumer csproj because there's no C#
        // namespace named "StoreKit" under that binding project.
        Assert.DoesNotContain("global::StoreKit.SKError", csOutput);
        Assert.DoesNotContain("global::StoreKit._SbwModuleErrorRegistry_StoreKit", csOutput);
    }

    [Fact]
    public void Emit_ModuleNamedFunctions_WrapperEscalatesToGlobalFunctions()
    {
        // A module literally named "Functions" → namespace Functions.
        // Renaming the wrapper to "Functions" wouldn't help (still stutters).
        // Should escalate to "GlobalFunctions".
        var (csOutput, _) = EmitModuleWithDependencies("Functions", new List<string>(),
            moduleDecl =>
            {
                moduleDecl.Methods.Add(new MethodDecl
                {
                    Name = "doSomething",
                    MangledName = "$s9Functions11doSomethingSiyF",
                    MethodType = MethodType.Static,
                    IsConstructor = false,
                    CSSignature = new List<ArgumentDecl>
                    {
                        new()
                        {
                            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                            Name = string.Empty,
                            PrivateName = string.Empty,
                            IsInOut = false,
                            IsGeneric = false,
                            ParentDecl = null,
                            ModuleDecl = moduleDecl
                        }
                    },
                    Throws = false,
                    IsAsync = false,
                    GenericParameters = new List<GenericArgumentDecl>(),
                    IsSynthesizedAccessor = false,
                    ParentDecl = moduleDecl,
                    ModuleDecl = moduleDecl
                });
            });

        Assert.Contains("namespace Functions", csOutput);
        Assert.Contains("public partial class GlobalFunctions", csOutput);
        Assert.DoesNotContain("public partial class Functions", csOutput);
    }

    [Fact]
    public void Emit_ModuleWithStutter_WrapperRenamedToFunctions()
    {
        // A module whose name matches its top-level namespace → wrapper should be renamed to "Functions"
        var (csOutput, _) = EmitModuleWithDependencies("ImagePipeline", new List<string>(),
            moduleDecl =>
            {
                moduleDecl.Methods.Add(new MethodDecl
                {
                    Name = "loadImage",
                    MangledName = "$s13ImagePipeline9loadImageSiyF",
                    MethodType = MethodType.Static,
                    IsConstructor = false,
                    CSSignature = new List<ArgumentDecl>
                    {
                        new()
                        {
                            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                            Name = string.Empty,
                            PrivateName = string.Empty,
                            IsInOut = false,
                            IsGeneric = false,
                            ParentDecl = null,
                            ModuleDecl = moduleDecl
                        }
                    },
                    Throws = false,
                    IsAsync = false,
                    GenericParameters = new List<GenericArgumentDecl>(),
                    IsSynthesizedAccessor = false,
                    ParentDecl = moduleDecl,
                    ModuleDecl = moduleDecl
                });
            });

        Assert.Contains("namespace ImagePipeline", csOutput);
        Assert.Contains("public partial class Functions", csOutput);
        Assert.DoesNotContain("public partial class ImagePipeline", csOutput);
    }

    [Fact]
    public void Emit_ModuleWithCustomNamespace_NoStutter_KeepsModuleName()
    {
        // Custom namespace pattern that doesn't stutter → keep module name as wrapper class
        var namespaceResolver = new NamespacePatternResolver("{Module}Bindings");
        var (csOutput, _) = EmitModuleWithDependencies("ImagePipeline", new List<string>(),
            moduleDecl =>
            {
                moduleDecl.Methods.Add(new MethodDecl
                {
                    Name = "loadImage",
                    MangledName = "$s13ImagePipeline9loadImageSiyF",
                    MethodType = MethodType.Static,
                    IsConstructor = false,
                    CSSignature = new List<ArgumentDecl>
                    {
                        new()
                        {
                            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                            Name = string.Empty,
                            PrivateName = string.Empty,
                            IsInOut = false,
                            IsGeneric = false,
                            ParentDecl = null,
                            ModuleDecl = moduleDecl
                        }
                    },
                    Throws = false,
                    IsAsync = false,
                    GenericParameters = new List<GenericArgumentDecl>(),
                    IsSynthesizedAccessor = false,
                    ParentDecl = moduleDecl,
                    ModuleDecl = moduleDecl
                });
            },
            namespaceResolver: namespaceResolver);

        Assert.Contains("namespace ImagePipelineBindings", csOutput);
        Assert.Contains("public partial class ImagePipeline", csOutput);
        Assert.DoesNotContain("public partial class Functions", csOutput);
    }

    [Fact]
    public void Emit_LabelOnlyDistinctFreeFunctions_KeepBothViaSecondaryDedup()
    {
        // Two free functions with same Swift name + same parameter type but different
        // argument labels (e.g., describe(forItem:) vs describe(fromValue:)) must both be
        // emitted: primary dedup uses the labelled signature, secondary dedup detects the
        // projected C# collision and names each from its OWN argument label. Neither keeps the
        // bare `Describe` — handing it to one of them would be a pick between equals that a
        // later upstream free function could revisit, which is the instability the label scheme
        // removes. Wires the actual ModuleHandler.Emit pipeline (not just the dedup helpers).
        var moduleDecl = new ModuleDecl
        {
            Name = "LabelDedup",
            Dependencies = new List<string>(),
            Types = new List<TypeDecl>(),
            Methods = new List<MethodDecl>(),
            Properties = new List<PropertyDecl>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };
        moduleDecl.Methods.Add(BuildLabelledMethod("describe", "forItem",
            "$s10LabelDedup8describe7forItemySi_tF", moduleDecl));
        moduleDecl.Methods.Add(BuildLabelledMethod("describe", "fromValue",
            "$s10LabelDedup8describe9fromValueySi_tF", moduleDecl));

        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        typeDatabase.AddModuleDatabase(new ModuleTypeDatabase("LabelDedup", "/fake/path"));

        var csStringWriter = new StringWriter();
        var swiftStringWriter = new StringWriter();
        var csWriter = new CSharpWriter(csStringWriter);
        var swiftWriter = new SwiftWriter(swiftStringWriter);

        var handler = new ModuleHandler(new Microsoft.Extensions.Logging.Abstractions.NullLogger<ModuleHandler>());
        var env = handler.Marshal(moduleDecl, typeDatabase);
        var loggerFactory = new Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory();
        var conductor = new Conductor(loggerFactory);
        // An explicit emission context. A module emit ENUMERATES the accumulators it registers
        // into, so it must own them outright rather than share them with anything else.
        handler.Emit(csWriter, swiftWriter, env, conductor,
            TypeHandlerContext.Empty with { EmissionContext = new ModuleEmissionContext() });

        var csOutput = csStringWriter.ToString();

        // Both methods kept — neither bumped to "DuplicateSignature" skip.
        Assert.DoesNotContain("DuplicateSignature", csOutput);

        // Each survives under a name built from its own label, so a consumer reading the binding
        // can tell which Swift function it is calling.
        var forItemCount = System.Text.RegularExpressions.Regex.Matches(csOutput, @"\bDescribeForItem\s*\(").Count;
        var fromValueCount = System.Text.RegularExpressions.Regex.Matches(csOutput, @"\bDescribeFromValue\s*\(").Count;
        Assert.True(forItemCount >= 1, $"Expected at least one 'DescribeForItem(' call site in output:\n{csOutput}");
        Assert.True(fromValueCount >= 1, $"Expected at least one 'DescribeFromValue(' call site in output:\n{csOutput}");

        // Neither the contested bare name nor a positional suffix reaches the surface.
        Assert.DoesNotMatch(@"\bDescribe\s*\(", csOutput);
        Assert.DoesNotMatch(@"\bDescribe2\s*\(", csOutput);
    }

    private static MethodDecl BuildLabelledMethod(string name, string argLabel, string mangledName, ModuleDecl moduleDecl)
    {
        return new MethodDecl
        {
            Name = name,
            MangledName = mangledName,
            MethodType = MethodType.Static,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                // Return type (void)
                new()
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                // Single Int parameter with the differentiating argument label.
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    Name = argLabel,
                    PrivateName = argLabel,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            Throws = false,
            IsAsync = false,
            GenericParameters = new List<GenericArgumentDecl>(),
            IsSynthesizedAccessor = false,
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };
    }

    [Fact]
    public void Emit_HiddenRequirementForwardSafeProtocol_AdmittedAsReadOnlyProxy()
    {
        // RealityFoundation `Material` shape: a non-class, non-Self protocol whose reverse
        // EveryProtocol conformance is blocked ONLY by a stripped `__`-prefixed hidden
        // requirement. The existential is still a valid forward READ target through its own
        // witness table, so ModuleHandler must admit it as a forward-only (read-only) proxy —
        // NOT fully suppress it (full suppression turned every `any P` / `[any P]` / `(any P)?`
        // getter into a throwing stub). Before the fix the protocol passed the purely-structural
        // suitableProtocols chain, landed in `suitableNames`, and was then excluded from the
        // read-only admission by its `!suitableNames` guard. Not reproducible in BindingTests —
        // the digester strips `__` names but the test toolchain keeps them — so this full-pipeline
        // unit test is the durable gate.
        var protocolDecl = BuildForwardSafeHiddenRequirementProtocol("MaterialFunction");
        var emissionCtx = EmitModuleWithProtocolReturningContext("TestModule", protocolDecl);

        Assert.True(emissionCtx.IsReadOnlyProxy("TestModule.MaterialFunction"),
            "A hidden-requirement forward-safe protocol should be admitted as a forward-only (read-only) proxy.");
    }

    [Fact]
    public void Emit_ForwardSafeProtocolWithoutHiddenRequirement_NotReadOnlyProxy()
    {
        // Discrimination guard: the SAME protocol WITHOUT the hidden-requirement flag has a
        // synthesizable reverse conformance, so it is a normal (non-read-only) EveryProtocol
        // proxy. This pins the read-only admission to the forward-safe reverse-impossible reason
        // itself, not to the protocol's member shape — so the fix can't silently start marking
        // ordinary protocols read-only.
        var protocolDecl = BuildForwardSafeHiddenRequirementProtocol("MaterialFunction");
        protocolDecl.HasUnsatisfiedHiddenRequirements = false;
        var emissionCtx = EmitModuleWithProtocolReturningContext("TestModule", protocolDecl);

        Assert.False(emissionCtx.IsReadOnlyProxy("TestModule.MaterialFunction"),
            "A protocol with a synthesizable reverse conformance must not be marked read-only.");
    }

    [Theory]
    [InlineData("Swift.Encodable")]
    [InlineData("Swift.Decodable")]
    [InlineData("Swift.Codable")]
    public void Emit_CodableRefiningProtocol_AdmittedAsReadOnlyProxyWithNoCarrierStub(string coding)
    {
        // The carrier cannot encode a C# implementation or build itself from a decoder, so a
        // protocol refining a coding protocol reads forward only: no carrier conformance, no
        // Encodable/Decodable stub on the carrier, a read-only proxy.
        var protocolDecl = BuildForwardSafeHiddenRequirementProtocol("Identified");
        protocolDecl.HasUnsatisfiedHiddenRequirements = false;
        protocolDecl.InheritedProtocols.Add(new NamedTypeSpec(coding));

        var emissionCtx = EmitModuleWithProtocolReturningContext("TestModule", protocolDecl, out var swiftOutput);

        Assert.True(emissionCtx.IsReadOnlyProxy("TestModule.Identified"));
        Assert.DoesNotContain(": Encodable", swiftOutput);
        Assert.DoesNotContain(": Decodable", swiftOutput);
        Assert.DoesNotContain("TestModule.Identified {", swiftOutput);
    }

    [Fact]
    public void Emit_ProtocolRefiningCodableThroughADependencyParent_AdmittedAsReadOnlyProxy()
    {
        // `Child: Dep.Parent` with `Dep.Parent: Codable`: the coding ancestry is followed across
        // the dependency, whose declarations the module's own protocol list does not hold.
        var depParent = BuildForwardSafeHiddenRequirementProtocol("Parent");
        depParent.HasUnsatisfiedHiddenRequirements = false;
        depParent.SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Dep.Parent");
        depParent.InheritedProtocols.Add(new NamedTypeSpec("Swift.Decodable"));
        depParent.InheritedProtocols.Add(new NamedTypeSpec("Swift.Encodable"));
        var child = BuildForwardSafeHiddenRequirementProtocol("Child");
        child.HasUnsatisfiedHiddenRequirements = false;
        child.InheritedProtocols.Add(new NamedTypeSpec("Dep.Parent"));

        var emissionCtx = EmitModuleWithProtocolReturningContext("TestModule", child, out _,
            module => module.DependencyProtocols = new Dictionary<string, List<ProtocolDecl>> { ["Dep"] = new() { depParent } });

        Assert.True(emissionCtx.IsReadOnlyProxy("TestModule.Child"));
    }

    // A non-class, non-Self protocol with one forward-safe instance method, blocked from reverse
    // conformance only by a stripped `__`-prefixed hidden requirement (HasUnsatisfiedHiddenRequirements).
    // Mirrors CreateSimpleProtocol + CreateProtocolWithMethod from EveryProtocolEmitterTests so it
    // passes the module-mangled-name gate for "TestModule".
    private static ProtocolDecl BuildForwardSafeHiddenRequirementProtocol(string name)
    {
        var protocol = new ProtocolDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}P",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            AssociatedTypes = new List<AssociatedTypeDecl>(),
            InheritedProtocols = new List<NamedTypeSpec>(),
            HasSelfRequirement = false,
            IsClassBound = false,
            HasUnsatisfiedHiddenRequirements = true,
            ParentDecl = null,
            ModuleDecl = null
        };

        protocol.Methods.Add(new MethodDecl
        {
            Name = "activate",
            MangledName = "$sactivate",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    Name = "",
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        });

        return protocol;
    }

    // Runs the actual ModuleHandler.Marshal + Emit pipeline over a single-protocol module with a
    // fresh emission context, and returns that context so the read-only admission decision can be
    // asserted directly.
    private static ModuleEmissionContext EmitModuleWithProtocolReturningContext(string moduleName, ProtocolDecl protocolDecl)
        => EmitModuleWithProtocolReturningContext(moduleName, protocolDecl, out _);

    private static ModuleEmissionContext EmitModuleWithProtocolReturningContext(
        string moduleName, ProtocolDecl protocolDecl, out string swiftOutput, Action<ModuleDecl> customizeModule = null)
    {
        var moduleDecl = new ModuleDecl
        {
            Name = moduleName,
            Dependencies = new List<string>(),
            Types = new List<TypeDecl>(),
            Methods = new List<MethodDecl>(),
            Properties = new List<PropertyDecl>(),
            Protocols = new List<ProtocolDecl> { protocolDecl },
            ParentDecl = null,
            ModuleDecl = null
        };
        protocolDecl.ModuleDecl = moduleDecl;
        customizeModule?.Invoke(moduleDecl);

        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        typeDatabase.AddModuleDatabase(new ModuleTypeDatabase(moduleName, "/fake/path"));

        var csStringWriter = new StringWriter();
        var swiftStringWriter = new StringWriter();
        var csWriter = new CSharpWriter(csStringWriter);
        var swiftWriter = new SwiftWriter(swiftStringWriter);

        var handler = new ModuleHandler(new Microsoft.Extensions.Logging.Abstractions.NullLogger<ModuleHandler>());
        var env = handler.Marshal(moduleDecl, typeDatabase);

        var loggerFactory = new Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory();
        var conductor = new Conductor(loggerFactory);

        var emissionCtx = new ModuleEmissionContext();
        var context = new TypeHandlerContext(null, new(), null, EmissionContext: emissionCtx);
        handler.Emit(csWriter, swiftWriter, env, conductor, context);

        swiftOutput = swiftStringWriter.ToString();
        return emissionCtx;
    }

    #endregion

    #region Helper Methods

    private static (string csOutput, string swiftOutput) EmitModuleWithDependencies(
        string moduleName,
        List<string> dependencies,
        Action<ModuleDecl> customizeModule = null,
        NamespacePatternResolver namespaceResolver = null,
        Action<ModuleEmissionContext> preEmitHook = null,
        Action<TypeDatabase> registerExtraTypes = null,
        Action<ModuleTypeDatabase> registerModuleTypes = null)
    {
        var moduleDecl = new ModuleDecl
        {
            Name = moduleName,
            Dependencies = dependencies,
            Types = new List<TypeDecl>(),
            Methods = new List<MethodDecl>(),
            Properties = new List<PropertyDecl>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };
        customizeModule?.Invoke(moduleDecl);

        var typeDatabase = new TypeDatabase();
        var module = new ModuleTypeDatabase(moduleName, "/fake/path");
        registerModuleTypes?.Invoke(module);
        typeDatabase.AddModuleDatabase(module);
        registerExtraTypes?.Invoke(typeDatabase);

        var csStringWriter = new StringWriter();
        var swiftStringWriter = new StringWriter();
        var csWriter = new CSharpWriter(csStringWriter);
        var swiftWriter = new SwiftWriter(swiftStringWriter);

        var handler = new ModuleHandler(new Microsoft.Extensions.Logging.Abstractions.NullLogger<ModuleHandler>(), namespaceResolver);
        var env = handler.Marshal(moduleDecl, typeDatabase);

        // Create a minimal conductor for the test
        var loggerFactory = new Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory();
        var conductor = new Conductor(loggerFactory, namespaceResolver);

        // Every emit gets its OWN context, hook or no hook, because a module emit both reads and
        // writes the accumulators on it: EmitFrameworkResolver enumerates EmittedSwiftObjectTypes
        // while emission is still registering into it. Two emits sharing one context therefore fail
        // with "Collection was modified; enumeration operation may not execute" — which is why
        // nothing hands out a shared one. A real run emits one module per process, so production
        // never had two emits to share between.
        var emissionContext = new ModuleEmissionContext();
        preEmitHook?.Invoke(emissionContext);
        var context = TypeHandlerContext.Empty with { EmissionContext = emissionContext };

        handler.Emit(csWriter, swiftWriter, env, conductor, context);

        return (csStringWriter.ToString(), swiftStringWriter.ToString());
    }

    private static PropertyDecl CreateProtocolProperty(string name, string typeName, ModuleDecl moduleDecl)
    {
        return new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = new NamedTypeSpec(typeName),
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl
                {
                    Method = new MethodDecl
                    {
                        Name = $"{name}_Get",
                        MangledName = $"$s{name}g",
                        MethodType = MethodType.Instance,
                        IsConstructor = false,
                        CSSignature = new List<ArgumentDecl>
                        {
                            new()
                            {
                                SwiftTypeSpec = new NamedTypeSpec(typeName),
                                Name = string.Empty,
                                PrivateName = string.Empty,
                                IsInOut = false,
                                IsGeneric = false,
                                ParentDecl = null,
                                ModuleDecl = moduleDecl
                            }
                        },
                        GenericParameters = new List<GenericArgumentDecl>(),
                        ParentDecl = null,
                        ModuleDecl = moduleDecl,
                        Throws = false,
                        IsAsync = false,
                        IsSynthesizedAccessor = false
                    }
                }
            },
            ParentDecl = null,
            ModuleDecl = moduleDecl
        };
    }

    [Fact]
    public void Emit_DoesNotEmitDependencyNamespaceUsingDirectives()
    {
        // Dependency using directives are not emitted — the generator uses fully-qualified
        // names for cross-module type references. Adding bare using directives would cause
        // compilation failures when dependency assemblies aren't referenced.
        var (csOutput, _) = EmitModuleWithDependencies("ImagePipelineUI", new List<string>(),
            moduleDecl =>
            {
                moduleDecl.DependencyModuleNames = new List<string> { "ImagePipeline" };
            });

        Assert.DoesNotContain("using ImagePipeline;", csOutput);
    }

    #endregion

    #region Emission Indentation Regression

    // A frozen struct projected as a C# class (Frozen | RequiresMemoryManagement) emits a nested
    // `Buffer` struct. Closing that Buffer must pop exactly ONE indent level. A prior bug popped
    // two levels (`Indent -= 2`) while writing a single closing brace, so the shared writer was
    // left one level short — every following member, and through the module type loop every
    // following top-level type, drifted toward column 0. This pins the cross-type cascade.
    [Fact]
    public void Emit_FrozenStructProjectedAsClass_KeepsFollowingTopLevelTypeIndented()
    {
        var (csOutput, _) = EmitModuleWithDependencies(
            "TestModule",
            new List<string>(),
            customizeModule: moduleDecl =>
            {
                MakeIndentFixtureStruct(moduleDecl, "BufferHost");
                MakeIndentFixtureStruct(moduleDecl, "PlainAfter");
            },
            registerExtraTypes: db =>
            {
                // The harness already registered the "TestModule" module database, so add these
                // types to the existing DB rather than a second module of the same name.
                db.AddOutOfModuleTypes(new[]
                {
                    IndentFixtureTypeRecord("BufferHost",
                        TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement),
                    IndentFixtureTypeRecord("PlainAfter", TypeRecordFlags.Frozen),
                });
            });

        // The buffer-projected class and its nested Buffer struct both emitted (the buggy path).
        Assert.Contains("public partial class BufferHost", csOutput);
        Assert.Contains("public struct Buffer {", csOutput);

        // The type declared AFTER the buffer-projected class must still sit one level inside the
        // namespace (4 spaces), never drift to column 0.
        Assert.Contains("    public unsafe partial struct PlainAfter", csOutput);
        Assert.DoesNotContain("\npublic unsafe partial struct PlainAfter", csOutput);
    }

    private static StructDecl MakeIndentFixtureStruct(ModuleDecl moduleDecl, string name)
    {
        var structDecl = new StructDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}VN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
            IsFrozen = true,
            MetadataAccessor = $"$s10TestModule{name.Length}{name}VMa"
        };
        moduleDecl.Types.Add(structDecl);
        return structDecl;
    }

    private static (SwiftTypeName, TypeRecord) IndentFixtureTypeRecord(string name, TypeRecordFlags flags)
    {
        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}");
        return (swiftTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", name),
            SwiftTypeName = swiftTypeName,
            MetadataAccessor = $"$s10TestModule{name.Length}{name}VMa",
            Flags = flags,
            Kind = TypeRecordKind.Struct
        });
    }

    #endregion

    #region Framework Resolver Emission Tests

    [Fact]
    public void Emit_FrameworkResolverIsInsideNamespace()
    {
        var (csOutput, _) = EmitModuleWithDependencies("TestModule", new List<string>());

        // The resolver class should appear between the namespace open and close
        var namespaceStart = csOutput.IndexOf("namespace TestModule");
        var resolverStart = csOutput.IndexOf("__SwiftFrameworkResolver_TestModule");
        var lastBrace = csOutput.LastIndexOf("}");

        Assert.True(namespaceStart >= 0, "namespace not found");
        Assert.True(resolverStart > namespaceStart, "resolver should be inside namespace");
        Assert.True(resolverStart < lastBrace, "resolver should be before closing brace");
    }

    [Fact]
    public void Emit_FrameworkResolverClassNameIncludesModuleName()
    {
        // Different module names should produce different class names
        var (csOutput1, _) = EmitModuleWithDependencies("ImagePipeline", new List<string>());
        var (csOutput2, _) = EmitModuleWithDependencies("VectorAnimation", new List<string>());

        Assert.Contains("__SwiftFrameworkResolver_ImagePipeline", csOutput1);
        Assert.DoesNotContain("__SwiftFrameworkResolver_VectorAnimation", csOutput1);
        Assert.Contains("__SwiftFrameworkResolver_VectorAnimation", csOutput2);
        Assert.DoesNotContain("__SwiftFrameworkResolver_ImagePipeline", csOutput2);
    }

    [Fact]
    public void Emit_ModuleInitializerClaimsNativeRegistrationsAsItsFirstStatement()
    {
        // The claim must run before anything else the initializer does — the contract handshake, the
        // resolver registration and every eager metadata registration — and outside the best-effort
        // catches, so a copy of the binding in a second load context is refused before its first
        // native call and the refusal cannot be swallowed.
        var (csOutput, _) = EmitModuleWithDependencies("TestModule", new List<string>());

        var initializer = csOutput.IndexOf("internal static void Initialize()", StringComparison.Ordinal);
        Assert.True(initializer >= 0);
        var bodyOpen = csOutput.IndexOf('{', initializer);
        var firstStatement = csOutput.Substring(bodyOpen + 1)
            .Split('\n')
            .Select(line => line.Trim())
            .First(line => line.Length > 0 && !line.StartsWith("//", StringComparison.Ordinal));

        Assert.Equal(
            "global::Swift.Runtime.NativeRegistrationOwnership.ClaimModule(\"TestModule\", " +
            "typeof(__SwiftFrameworkResolver_TestModule).Assembly);",
            firstStatement);
        var claim = csOutput.IndexOf("NativeRegistrationOwnership.ClaimModule", StringComparison.Ordinal);
        Assert.True(claim < csOutput.IndexOf("RuntimeContract.AssertCompatible", StringComparison.Ordinal));
        Assert.True(claim < csOutput.IndexOf("SwiftFrameworkResolver.RegisterForAssembly", StringComparison.Ordinal));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(csOutput, @"NativeRegistrationOwnership\.ClaimModule"));
    }

    [Fact]
    public void Emit_ModuleInitializer_ContractCheckPrecedesRegistrations()
    {
        // The contract check is the single unconditional guard BEFORE the best-effort
        // (try/catch) framework-resolver and factory registrations — so an incompatible
        // binding cannot silently fall through to a later dispatch failure.
        var (csOutput, _) = EmitModuleWithDependencies("TestModule", new List<string>());

        var assertIdx = csOutput.IndexOf("RuntimeContract.AssertCompatible(");
        var resolverIdx = csOutput.IndexOf("SwiftFrameworkResolver.RegisterForAssembly");

        Assert.True(assertIdx >= 0, "AssertCompatible call not found");
        Assert.True(resolverIdx >= 0, "RegisterForAssembly call not found");
        Assert.True(assertIdx < resolverIdx,
            "AssertCompatible must precede the framework-resolver registration");
    }

    #endregion

    #region Witness Table Registration Emission Tests

    [Fact]
    public void Emit_HashableConformanceRegistersWitnessAndFactory()
    {
        // When a type has an ISwiftHashable conformance recorded on the emission context,
        // the emitted [ModuleInitializer] should contain a RegisterWitnessTable call.
        var csOutput = EmitModuleWithPrePopulatedConformances(
            "TestModule",
            swiftObjectTypes: new[] { "MyStruct" },
            conformances: new[] { ("MyStruct", "ISwiftHashable") });

        Assert.Contains("RegisterWitnessTable<MyStruct, ISwiftHashable>()", csOutput);

        Assert.Contains("RegisterConformanceFactory<MyStruct, ISwiftHashable>()", csOutput);
        Assert.Contains("RegisterWitnessTable<MyStruct, ISwiftHashable>()", csOutput);
    }

    [Fact]
    public void Emit_EmitsRegisterWitnessTableForAllConformances()
    {
        // All protocol conformances should emit RegisterWitnessTable (not just ISwiftHashable).
        // Pre-registering witness tables during module init avoids runtime SIGKILL on NativeAOT device.
        var csOutput = EmitModuleWithPrePopulatedConformances(
            "TestModule",
            swiftObjectTypes: new[] { "MyStruct" },
            conformances: new[] { ("MyStruct", "IEquatable<MyStruct>") });

        Assert.Contains("RegisterWitnessTable<MyStruct, IEquatable<MyStruct>>()", csOutput);
    }

    [Fact]
    public void Emit_EmitsRegisterWitnessTableForAllConformanceTypes()
    {
        // All conformances should get RegisterWitnessTable calls (not just ISwiftHashable).
        var csOutput = EmitModuleWithPrePopulatedConformances(
            "TestModule",
            swiftObjectTypes: new[] { "TypeA", "TypeB" },
            conformances: new[]
            {
                ("TypeA", "ISwiftHashable"),
                ("TypeB", "ISwiftHashable"),
                ("TypeA", "IEquatable<TypeA>")
            });

        Assert.Contains("RegisterWitnessTable<TypeA, ISwiftHashable>()", csOutput);
        Assert.Contains("RegisterWitnessTable<TypeB, ISwiftHashable>()", csOutput);
        Assert.Contains("RegisterWitnessTable<TypeA, IEquatable<TypeA>>()", csOutput);
        // 3 RegisterWitnessTable calls (one per conformance)
        var count = csOutput.Split("RegisterWitnessTable").Length - 1;
        Assert.Equal(3, count);
    }

    [Theory]
    [InlineData("Mode", "global::Swift.ISwiftHashable", "$s10TestModule4ModeOSHAAMc")]
    [InlineData("Handle.Kind", "global::Swift.ISwiftHashable", "$s10TestModule6HandleV4KindOSHAAMc")]
    [InlineData("Mode", "global::Swift.ISwiftEquatable", "$s10TestModule4ModeOSQAAMc")]
    public void Emit_EmitsConformanceSymbolRegistrationForSimpleEnum(
        string typeName, string protocolInterface, string symbol)
    {
        // RegisterConformanceFactory/RegisterWitnessTable are both constrained to ISwiftObject,
        // which a projected C# enum can never implement. The symbol-keyed registration is the
        // only lane that can declare such an enum's conformance, so the module initializer must
        // emit it for every simple enum whose ABI declares one.
        var emissionCtx = new ModuleEmissionContext();
        emissionCtx.RecordSimpleEnumConformance(typeName, protocolInterface, symbol, "/tmp/TestModule.dylib");

        var csOutput = EmitModuleWithEmissionContext("TestModule", emissionCtx);

        Assert.Contains(
            $"RegisterConformanceSymbol(typeof({typeName}), typeof({protocolInterface}), \"/tmp/TestModule.dylib\", \"{symbol}\")",
            csOutput);
    }

    [Fact]
    public void Emit_ConformanceSymbolRegistrationIsFailSoft()
    {
        // Module init runs before any user code and cannot be allowed to throw: a conformance
        // the running OS does not export must degrade to the pre-existing "no witness table"
        // failure at the call site, not a type-initializer crash at load.
        var emissionCtx = new ModuleEmissionContext();
        emissionCtx.RecordSimpleEnumConformance(
            "Mode", "global::Swift.ISwiftHashable", "$s10TestModule4ModeOSHAAMc", "/tmp/TestModule.dylib");

        var csOutput = EmitModuleWithEmissionContext("TestModule", emissionCtx);

        var line = csOutput.Split('\n').Single(l => l.Contains("RegisterConformanceSymbol"));
        Assert.StartsWith("try {", line.Trim());
        Assert.Contains("catch { }", line);
    }

    [Fact]
    public void Emit_NoSimpleEnumConformances_EmitsNoConformanceSymbolRegistration()
    {
        // A module with no simple-enum conformance recorded must not emit the call at all.
        var emissionCtx = new ModuleEmissionContext();
        emissionCtx.RecordSwiftObjectType("MyStruct");

        var csOutput = EmitModuleWithEmissionContext("TestModule", emissionCtx);

        Assert.DoesNotContain("RegisterConformanceSymbol", csOutput);
    }

    [Fact]
    public void Emit_MultipleSimpleEnumConformances_EmitsOneRegistrationEach()
    {
        var emissionCtx = new ModuleEmissionContext();
        emissionCtx.RecordSimpleEnumConformance(
            "Handle.Kind", "global::Swift.ISwiftHashable", "$sHashableSymbolMc", "/tmp/TestModule.dylib");
        emissionCtx.RecordSimpleEnumConformance(
            "Handle.Kind", "global::Swift.ISwiftEquatable", "$sEquatableSymbolMc", "/tmp/TestModule.dylib");
        emissionCtx.RecordSimpleEnumConformance(
            "Mode", "global::Swift.ISwiftHashable", "$sModeHashableSymbolMc", "/tmp/TestModule.dylib");
        // A repeat of an already-recorded (type, protocol) pair must collapse.
        emissionCtx.RecordSimpleEnumConformance(
            "Mode", "global::Swift.ISwiftHashable", "$sModeHashableSymbolMc", "/tmp/TestModule.dylib");

        var csOutput = EmitModuleWithEmissionContext("TestModule", emissionCtx);

        Assert.Equal(3, csOutput.Split("RegisterConformanceSymbol").Length - 1);
    }

    [Fact]
    public void Emit_BoundGenericType_RegisteredInModuleInitializer()
    {
        // Fix F: Closed generic types (Pair<CoordinateRef, LabelRef>) must be pre-registered
        // in the module initializer for NativeAOT. Without this, NativeAOT trims the explicit
        // ISwiftObject.GetTypeMetadata() on closed generics, causing MarshalFromSwift<T> to fail.
        var emissionCtx = new ModuleEmissionContext();
        emissionCtx.RecordSwiftObjectType("CoordinateRef");
        emissionCtx.RecordBoundGenericSwiftObjectType("TestModule.Pair<TestModule.CoordinateRef, TestModule.LabelRef>");

        var csOutput = EmitModuleWithEmissionContext("TestModule", emissionCtx);

        // Both non-generic and closed generic types should appear in module initializer
        Assert.Contains("RegisterSwiftObjectFactory<CoordinateRef>()", csOutput);
        Assert.Contains("RegisterSwiftObjectFactory<TestModule.Pair<TestModule.CoordinateRef, TestModule.LabelRef>>()", csOutput);
        Assert.Contains("GetTypeMetadata", csOutput);
    }

    [Fact]
    public void RecordBoundGenericSwiftObjectType_SkipsNonGenericTypes()
    {
        var emissionCtx = new ModuleEmissionContext();
        emissionCtx.RecordBoundGenericSwiftObjectType("SimpleType");

        // Non-generic types should not be recorded via this method
        Assert.Empty(emissionCtx.EmittedSwiftObjectTypes);
    }

    [Fact]
    public void RecordBoundGenericSwiftObjectType_DeduplicatesEntries()
    {
        var emissionCtx = new ModuleEmissionContext();
        emissionCtx.RecordBoundGenericSwiftObjectType("Mod.Pair<Mod.A, Mod.B>");
        emissionCtx.RecordBoundGenericSwiftObjectType("Mod.Pair<Mod.A, Mod.B>");

        Assert.Single(emissionCtx.EmittedSwiftObjectTypes);
    }

    [Fact]
    public void RecordBoundGenericSwiftObjectType_SkipsOpenGenerics()
    {
        var emissionCtx = new ModuleEmissionContext();
        emissionCtx.RecordBoundGenericSwiftObjectType("Box<T>");
        emissionCtx.RecordBoundGenericSwiftObjectType("Pair<T1, T2>");

        // Open generics (unresolved type params) should not be recorded
        Assert.Empty(emissionCtx.EmittedSwiftObjectTypes);
    }

    [Fact]
    public void RecordBoundGenericSwiftObjectType_SkipsNestedOpenGenerics()
    {
        // P2: Nested generics like Outer<Mod.Pair<T, Mod.B>, Mod.C> must NOT be recorded.
        // The naive Split(',') approach misclassifies this as closed because fragments
        // contain dots from the outer type. The depth-aware parser catches it.
        var emissionCtx = new ModuleEmissionContext();
        emissionCtx.RecordBoundGenericSwiftObjectType("Outer<Mod.Pair<T, Mod.B>, Mod.C>");

        Assert.Empty(emissionCtx.EmittedSwiftObjectTypes);
    }

    [Fact]
    public void RecordBoundGenericSwiftObjectType_AcceptsNestedClosedGenerics()
    {
        var emissionCtx = new ModuleEmissionContext();
        emissionCtx.RecordBoundGenericSwiftObjectType("Outer<Mod.Pair<Mod.A, Mod.B>, Mod.C>");

        // All top-level args are qualified: "Mod.Pair<Mod.A, Mod.B>" and "Mod.C"
        Assert.Single(emissionCtx.EmittedSwiftObjectTypes);
    }

    [Theory]
    [InlineData("A<B.X<C.Y, D.Z>, E.W>", new[] { "B.X<C.Y, D.Z>", "E.W" })]
    [InlineData("Pair<Mod.A, Mod.B>", new[] { "Mod.A", "Mod.B" })]
    [InlineData("Box<T>", new[] { "T" })]
    [InlineData("Outer<Mod.Pair<T, Mod.B>, Mod.C>", new[] { "Mod.Pair<T, Mod.B>", "Mod.C" })]
    public void SplitTopLevelTypeArgs_ParsesCorrectly(string typeName, string[] expected)
    {
        var result = ModuleEmissionContext.SplitTopLevelTypeArgs(typeName);
        Assert.Equal(expected, result);
    }

    /// <summary>
    /// Helper that emits a module with pre-populated emission context entries (factory types + conformances),
    /// bypassing the full type handler pipeline. This directly tests EmitFrameworkResolver output.
    /// </summary>
    private static string EmitModuleWithPrePopulatedConformances(
        string moduleName,
        string[] swiftObjectTypes,
        (string TypeName, string ProtocolInterface)[] conformances)
    {
        var moduleDecl = new ModuleDecl
        {
            Name = moduleName,
            Dependencies = new List<string>(),
            Types = new List<TypeDecl>(),
            Methods = new List<MethodDecl>(),
            Properties = new List<PropertyDecl>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        var typeDatabase = new TypeDatabase();
        var module = new ModuleTypeDatabase(moduleName, "/fake/path");
        typeDatabase.AddModuleDatabase(module);

        // Create a fresh emission context and populate it
        var emissionCtx = new ModuleEmissionContext();
        foreach (var typeName in swiftObjectTypes)
            emissionCtx.RecordSwiftObjectType(typeName);
        foreach (var (typeName, protocolName) in conformances)
            emissionCtx.RecordConformance(typeName, protocolName);

        var csStringWriter = new StringWriter();
        var swiftStringWriter = new StringWriter();
        var csWriter = new CSharpWriter(csStringWriter);
        var swiftWriter = new SwiftWriter(swiftStringWriter);

        var handler = new ModuleHandler(new Microsoft.Extensions.Logging.Abstractions.NullLogger<ModuleHandler>());
        var env = handler.Marshal(moduleDecl, typeDatabase);

        var loggerFactory = new Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory();
        var conductor = new Conductor(loggerFactory);

        // Use a TypeHandlerContext with our custom emission context
        var context = new TypeHandlerContext(null, new(), null, EmissionContext: emissionCtx);
        handler.Emit(csWriter, swiftWriter, env, conductor, context);

        return csStringWriter.ToString();
    }

    /// <summary>
    /// Helper that emits a module with a pre-populated ModuleEmissionContext.
    /// Used when tests need to call methods like RecordBoundGenericSwiftObjectType directly.
    /// </summary>
    private static string EmitModuleWithEmissionContext(string moduleName, ModuleEmissionContext emissionCtx)
    {
        var moduleDecl = new ModuleDecl
        {
            Name = moduleName,
            Dependencies = new List<string>(),
            Types = new List<TypeDecl>(),
            Methods = new List<MethodDecl>(),
            Properties = new List<PropertyDecl>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        var typeDatabase = new TypeDatabase();
        var module = new ModuleTypeDatabase(moduleName, "/fake/path");
        typeDatabase.AddModuleDatabase(module);

        var csStringWriter = new StringWriter();
        var swiftStringWriter = new StringWriter();
        var csWriter = new CSharpWriter(csStringWriter);
        var swiftWriter = new SwiftWriter(swiftStringWriter);

        var handler = new ModuleHandler(new Microsoft.Extensions.Logging.Abstractions.NullLogger<ModuleHandler>());
        var env = handler.Marshal(moduleDecl, typeDatabase);

        var loggerFactory = new Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory();
        var conductor = new Conductor(loggerFactory);

        var context = new TypeHandlerContext(null, new(), null, EmissionContext: emissionCtx);
        handler.Emit(csWriter, swiftWriter, env, conductor, context);

        return csStringWriter.ToString();
    }

    #endregion

    #region IsMangledNameFromModule Tests

    [Theory]
    [InlineData("$s9CryptoLib3AESCfd", "CryptoLib", true)]
    [InlineData("$s9CryptoLib6SHA256V", "CryptoLib", true)]
    [InlineData("$sSl", "CryptoLib", false)]
    [InlineData("$ss17FixedWidthIntegerP", "CryptoLib", false)]
    [InlineData("$sSB", "CryptoLib", false)]
    [InlineData("$s13ImagePipeline11ImageLoaderCN", "ImagePipeline", true)]
    [InlineData("$s13ImagePipeline11ImageLoaderCN", "CryptoLib", false)]
    [InlineData("", "CryptoLib", false)]
    [InlineData("$s9CryptoLib3AESCfd", "", false)]
    public void IsMangledNameFromModule_CorrectlyIdentifiesModuleOrigin(string mangledName, string moduleName, bool expected)
    {
        Assert.Equal(expected, ModuleHandler.IsMangledNameFromModule(mangledName, moduleName));
    }

    [Theory]
    // Apple `@_implementationOnly` umbrella collapse: the source module's protocols may carry
    // mangled names that encode the umbrella module. The filter must accept either prefix when
    // apple-frameworks.json registers a compileImportModule remap, otherwise the protocols are
    // silently dropped from the source module's emission pass and downstream proxy references
    // dangle (CS0246 in cross-module consumers).
    [InlineData("$s10RealityKit9ComponentP", "RealityFoundation", true)]
    [InlineData("$s10RealityKit12HasAnchoringP", "RealityFoundation", true)]
    [InlineData("$s10RealityKit21SynchronizationPeerIDP", "RealityFoundation", true)]
    [InlineData("$s10RealityKit22SynchronizationServiceP", "RealityFoundation", true)]
    // Native (non-umbrella) prefix still accepted for the same module.
    [InlineData("$s17RealityFoundation12BindableDataP", "RealityFoundation", true)]
    // Umbrella's own emission pass: the umbrella module name has no remap, so only its native
    // prefix is accepted (no recursive expansion).
    [InlineData("$s10RealityKit9ComponentP", "RealityKit", true)]
    [InlineData("$s17RealityFoundation12BindableDataP", "RealityKit", false)]
    // Other modules are unaffected by RealityFoundation's umbrella mapping.
    [InlineData("$s10RealityKit9ComponentP", "CryptoLib", false)]
    public void IsMangledNameFromModule_AcceptsCompileImportUmbrellaPrefix(string mangledName, string moduleName, bool expected)
    {
        Assert.Equal(expected, ModuleHandler.IsMangledNameFromModule(mangledName, moduleName));
    }

    #endregion

    #region CQ-3: Module-Internal Type Suppression Tests

    [Fact]
    public void Emit_InternalProtocol_ExcludedFromEveryProtocol()
    {
        // Issue Q: Internal/@_spi protocols should not be included in EveryProtocol conformance.
        // Regression: 884 errors from conforming to internal protocols.
        var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
            customizeModule: module =>
            {
                // Public protocol — should be included
                var publicProtocol = new ProtocolDecl
                {
                    Name = "PublicProto",
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.PublicProto"),
                    MangledName = "$s10TestModule11PublicProtoP",
                    IsModuleInternal = false,
                    HasSelfRequirement = false,
                    IsClassBound = false,
                    Properties = new List<PropertyDecl>
                    {
                        CreateProtocolProperty("value", "Swift.Int", module)
                    },
                    Methods = new List<MethodDecl>(),
                    Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(),
                    Subscripts = new List<SubscriptDecl>(),
                    AssociatedTypes = new List<AssociatedTypeDecl>(),
                    InheritedProtocols = new List<NamedTypeSpec>(),
                    ParentDecl = module,
                    ModuleDecl = module
                };

                // Internal/@_spi protocol — should be excluded
                var internalProtocol = new ProtocolDecl
                {
                    Name = "InternalProto",
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.InternalProto"),
                    MangledName = "$s10TestModule13InternalProtoP",
                    IsModuleInternal = true,
                    HasSelfRequirement = false,
                    IsClassBound = false,
                    Properties = new List<PropertyDecl>
                    {
                        CreateProtocolProperty("secret", "Swift.Int", module)
                    },
                    Methods = new List<MethodDecl>(),
                    Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(),
                    Subscripts = new List<SubscriptDecl>(),
                    AssociatedTypes = new List<AssociatedTypeDecl>(),
                    InheritedProtocols = new List<NamedTypeSpec>(),
                    ParentDecl = module,
                    ModuleDecl = module
                };

                module.Protocols.Add(publicProtocol);
                module.Protocols.Add(internalProtocol);
            });

        // Public protocol should be conformable
        Assert.Contains("TestModule.PublicProto", swiftOutput);
        // Internal protocol should NOT be in the EveryProtocol conformance
        Assert.DoesNotContain("TestModule.InternalProto", swiftOutput);
    }

    [Fact]
    public void Emit_ProtocolWithInternalTypeInMethodSignature_ExcludedFromEveryProtocol()
    {
        // Issue Q continued: Even if a protocol is public, if its method signatures
        // reference types from the current module that are not in the type database
        // (i.e., internal types), EveryProtocol can't conform because the wrapper
        // module can't access those types.
        var (_, swiftOutput) = EmitModuleWithDependencies("TestModule", new List<string>(),
            customizeModule: module =>
            {
                // Protocol whose method takes an internal type parameter
                var protocolWithInternalType = new ProtocolDecl
                {
                    Name = "InternalTypedProto",
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.InternalTypedProto"),
                    MangledName = "$s10TestModule18InternalTypedProtoP",
                    IsModuleInternal = false, // protocol itself is public
                    HasSelfRequirement = false,
                    IsClassBound = false,
                    Properties = new List<PropertyDecl>(),
                    Methods = new List<MethodDecl>
                    {
                        new()
                        {
                            Name = "process",
                            MangledName = "$s10TestModule18InternalTypedProtoP7processyyAA0E7ContextVF",
                            MethodType = MethodType.Instance,
                            IsConstructor = false,
                            CSSignature = new List<ArgumentDecl>
                            {
                                new()
                                {
                                    SwiftTypeSpec = new TupleTypeSpec(new List<TypeSpec>()),
                                    Name = string.Empty,
                                    PrivateName = string.Empty,
                                    IsInOut = false,
                                    IsGeneric = false,
                                    ParentDecl = null,
                                    ModuleDecl = module
                                },
                                new()
                                {
                                    // "TestModule.InternalContext" is NOT in the type database
                                    SwiftTypeSpec = new NamedTypeSpec("TestModule.InternalContext"),
                                    Name = "context",
                                    PrivateName = "context",
                                    IsInOut = false,
                                    IsGeneric = false,
                                    ParentDecl = null,
                                    ModuleDecl = module
                                }
                            },
                            Throws = false,
                            IsAsync = false,
                            GenericParameters = new List<GenericArgumentDecl>(),
                            IsSynthesizedAccessor = false,
                            ParentDecl = null,
                            ModuleDecl = module
                        }
                    },
                    Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(),
                    Subscripts = new List<SubscriptDecl>(),
                    AssociatedTypes = new List<AssociatedTypeDecl>(),
                    InheritedProtocols = new List<NamedTypeSpec>(),
                    ParentDecl = module,
                    ModuleDecl = module
                };

                // Protocol with only public types — should be included
                var publicProtocol = new ProtocolDecl
                {
                    Name = "PublicTypedProto",
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.PublicTypedProto"),
                    MangledName = "$s10TestModule15PublicTypedProtoP",
                    IsModuleInternal = false,
                    HasSelfRequirement = false,
                    IsClassBound = false,
                    Properties = new List<PropertyDecl>
                    {
                        CreateProtocolProperty("count", "Swift.Int", module)
                    },
                    Methods = new List<MethodDecl>(),
                    Types = new List<TypeDecl>(),
                    Operators = new List<OperatorDecl>(),
                    Subscripts = new List<SubscriptDecl>(),
                    AssociatedTypes = new List<AssociatedTypeDecl>(),
                    InheritedProtocols = new List<NamedTypeSpec>(),
                    ParentDecl = module,
                    ModuleDecl = module
                };

                module.Protocols.Add(protocolWithInternalType);
                module.Protocols.Add(publicProtocol);
            });

        // Protocol with internal type reference should NOT be in EveryProtocol
        Assert.DoesNotContain("TestModule.InternalTypedProto", swiftOutput);
        // Protocol with only public/standard types should be included
        Assert.Contains("TestModule.PublicTypedProto", swiftOutput);
    }

    #endregion

    #region Namespace/Type Collision Tests

    [Fact]
    public void QualifyNamespaceReferences_RenamedNestedType_NotQualified()
    {
        // Bug: When a nested type is renamed (e.g., Connection → ConnectionKind to avoid
        // property collision), QualifyNamespaceReferences must use the C# name (ConnectionKind),
        // not the Swift name (Connection), in the nestedTypeNames set. Otherwise, qualified
        // references using the renamed type get incorrectly global:: qualified.
        var input = "public static void GetDescription(this NetworkMonitor.ConnectionKind self)";
        var nestedTypeNames = new HashSet<string> { "ConnectionKind" }; // C# name after rename

        var result = StringEmitter.QualifyNamespaceReferences(input, "NetworkMonitor", nestedTypeNames);

        // Nested type reference should NOT get global:: qualification
        Assert.Contains("NetworkMonitor.ConnectionKind", result);
        Assert.DoesNotContain("global::NetworkMonitor.ConnectionKind", result);
    }

    [Fact]
    public void QualifyNamespaceReferences_NonNestedType_GetsGlobalQualified()
    {
        // Non-nested types in the same namespace should get global:: qualification
        var input = "public class NetworkMonitorConnectionKindExtensions : NetworkMonitor.SomeOtherType";
        var nestedTypeNames = new HashSet<string> { "ConnectionKind" };

        var result = StringEmitter.QualifyNamespaceReferences(input, "NetworkMonitor", nestedTypeNames);

        // Non-nested type should get global:: qualification
        Assert.Contains("global::NetworkMonitor.SomeOtherType", result);
    }

    [Fact]
    public void QualifyNamespaceReferences_SwiftNameNotInSet_GetsIncorrectlyQualified()
    {
        // Demonstrates the bug: if the SET uses Swift name "Connection" instead of C# name
        // "ConnectionKind", the renamed type gets incorrectly qualified.
        var input = "public static void GetDescription(this NetworkMonitor.ConnectionKind self)";
        var swiftNames = new HashSet<string> { "Connection" }; // Wrong: Swift name, not C#

        var result = StringEmitter.QualifyNamespaceReferences(input, "NetworkMonitor", swiftNames);

        // With the wrong set, it would get incorrectly qualified
        Assert.Contains("global::NetworkMonitor.ConnectionKind", result);
    }

    [Fact]
    public void QualifyNamespaceReferences_TypeDatabaseRename_NestedTypeExcludedViaLookup()
    {
        // Integration test: exercises the same TypeDatabase-driven code path as ModuleEmitter.cs:95-107.
        // If the PrecomputeNestedTypeRenames or TypeDatabase lookup in ModuleEmitter regresses,
        // this test catches it.

        // 1. Set up TypeDatabase with a module where a class name matches the module name
        var typeDatabase = new TypeDatabase();
        var module = new ModuleTypeDatabase("NetworkMonitor", "/tmp/NetworkMonitor.dylib");

        var parentSwiftName = SwiftTypeName.FromModuleQualifiedName("NetworkMonitor.NetworkMonitor");
        module.RegisterType(parentSwiftName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("NetworkMonitor", "NetworkMonitor"),
            SwiftTypeName = parentSwiftName,
            MetadataAccessor = "$sMa",
            Flags = TypeRecordFlags.None,
            Kind = TypeRecordKind.Class
        });

        var nestedSwiftName = SwiftTypeName.FromModuleQualifiedName("NetworkMonitor.NetworkMonitor.Connection");
        module.RegisterType(nestedSwiftName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("NetworkMonitor", "NetworkMonitor.Connection"),
            SwiftTypeName = nestedSwiftName,
            MetadataAccessor = "$sMa",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Enum
        });

        typeDatabase.AddModuleDatabase(module);

        // 2. Create ModuleDecl with a class sharing the module name, containing a nested enum
        //    and a property that collides with the nested type name
        var moduleDecl = new ModuleDecl
        {
            Name = "NetworkMonitor",
            Dependencies = new List<string>(),
            Types = new List<TypeDecl>(),
            Methods = new List<MethodDecl>(),
            Properties = new List<PropertyDecl>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        var nestedEnumDecl = new EnumDecl
        {
            Name = "Connection",
            SwiftTypeName = nestedSwiftName,
            MangledName = "$sMa",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            IsFrozen = true,
            ParentDecl = null!, // Set below
            ModuleDecl = moduleDecl,
            MetadataAccessor = "$sMa",
        };

        var classDecl = new ClassDecl
        {
            Name = "NetworkMonitor",
            SwiftTypeName = parentSwiftName,
            MangledName = "$sMa",
            Properties = new List<PropertyDecl>
            {
                new()
                {
                    Name = "connection",
                    SwiftTypeSpec = new NamedTypeSpec("NetworkMonitor.NetworkMonitor") { InnerType = new NamedTypeSpec("Connection") },
                    IsStatic = false,
                    HasStorage = true,
                    Accessors = new List<AccessorDecl>(),
                    ParentDecl = null!, // Set implicitly
                    ModuleDecl = moduleDecl
                }
            },
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl> { nestedEnumDecl },
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };
        nestedEnumDecl.ParentDecl = classDecl;
        moduleDecl.Types.Add(classDecl);

        // 3. Run PrecomputeNestedTypeRenames — this renames Connection → ConnectionKind in TypeDatabase
        NameProvider.PrecomputeNestedTypeRenames(moduleDecl, typeDatabase);

        // 4. Build nestedTypeNames the same way ModuleEmitter.cs:92-107 does
        var collisionType = moduleDecl.Types.FirstOrDefault(t => t.Name == "NetworkMonitor");
        Assert.NotNull(collisionType);

        var nestedTypeNames = new HashSet<string>();
        if (collisionType is TypeDecl td)
        {
            foreach (var nested in td.Types)
            {
                var csLeafName = NameProvider.ToPascalCaseForTypeName(nested.Name);
                if (typeDatabase.TryGetTypeRecord(nested.SwiftTypeName, out var nestedRecord))
                {
                    var csName = nestedRecord.CSharpTypeName.Name;
                    var lastDot = csName.LastIndexOf('.');
                    if (lastDot >= 0)
                        csLeafName = csName.Substring(lastDot + 1);
                }
                nestedTypeNames.Add(csLeafName);
            }
        }

        // Verify the set contains the RENAMED C# name, not the Swift name
        Assert.Contains("ConnectionKind", nestedTypeNames);
        Assert.DoesNotContain("Connection", nestedTypeNames);

        // 5. QualifyNamespaceReferences with the TypeDatabase-derived set
        var input = "public static void GetDescription(this NetworkMonitor.ConnectionKind self)";
        var result = StringEmitter.QualifyNamespaceReferences(input, "NetworkMonitor", nestedTypeNames);

        // Renamed nested type should NOT get global:: qualification
        Assert.Contains("NetworkMonitor.ConnectionKind", result);
        Assert.DoesNotContain("global::NetworkMonitor.ConnectionKind", result);
    }

    [Fact]
    public void QualifyNamespaceReferences_UnderscorePrefixedType_GetsGlobalQualified()
    {
        // A module declaring a class with the module's own name turns every unqualified
        // `Module.Type` reference into a nested-type lookup on that class, which fails.
        // Projected companion types keep a leading-underscore prefix, so they need the same
        // qualification as PascalCase ones — the type is a namespace member either way.
        var input = "public static void Register(RsaKit._objc_ClearMessage message)";

        var result = StringEmitter.QualifyNamespaceReferences(input, "RsaKit", new HashSet<string>());

        Assert.Contains("global::RsaKit._objc_ClearMessage", result);
    }

    [Fact]
    public void QualifyNamespaceReferences_StaticMemberAccess_NotQualified()
    {
        // The counterpart to the underscore case: a lowercase start marks a member access on
        // the colliding class rather than a namespace member, so rewriting it would retarget
        // a real static call at the namespace and break it.
        var input = "var value = RsaKit.sharedInstance;";

        var result = StringEmitter.QualifyNamespaceReferences(input, "RsaKit", new HashSet<string>());

        Assert.DoesNotContain("global::RsaKit.sharedInstance", result);
        Assert.Contains("RsaKit.sharedInstance", result);
    }

    [Fact]
    public void QualifyNamespaceReferences_AlreadyQualifiedReference_NotDoubleQualified()
    {
        // The pass runs over output that already contains qualified references; re-qualifying
        // one would produce `global::global::`, which does not parse.
        var input = "public static void Use(global::RsaKit.PublicKey key)";

        var result = StringEmitter.QualifyNamespaceReferences(input, "RsaKit", new HashSet<string>());

        Assert.DoesNotContain("global::global::", result);
        Assert.Contains("global::RsaKit.PublicKey", result);
    }

    [Fact]
    public void QualifyNamespaceReferences_LargeOutput_IsLinearAndExact()
    {
        // A colliding module's whole output passes through here, and a large one holds tens of
        // thousands of references. A pass that copied the rest of the text at each of them took
        // time in the product of the two; this input made it run for minutes.
        const int lines = 60_000;
        var input = new System.Text.StringBuilder();
        var expected = new System.Text.StringBuilder();
        for (int i = 0; i < lines; i++)
        {
            input.Append("    public Acme.PublicKey Key").Append(i).Append(" => Acme.Nested.Make(Acme.sharedInstance);\n");
            expected.Append("    public global::Acme.PublicKey Key").Append(i).Append(" => Acme.Nested.Make(Acme.sharedInstance);\n");
        }
        var journal = new TextEditJournal();
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var result = StringEmitter.QualifyNamespaceReferences(input.ToString(), "Acme", new HashSet<string> { "Nested" }, journal);

        clock.Stop();
        Assert.Equal(expected.ToString(), result);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"qualifying {lines} lines took {clock.Elapsed}");
    }

    #endregion

    #region Binding-internal references to consumer markers

    /// <summary>
    /// A refined protocol's proxy is assignable to the interface of every protocol it refines, and
    /// the runtime can only rebuild its container with the requested protocol's witness table when
    /// the module initializer registered each emitted proxy with its interface, its existential
    /// layout and its protocol descriptor (Swift.Runtime's SwiftProtocolRegistry).
    /// </summary>
    [Fact]
    public void Emit_ProtocolProxies_RegisterInterfaceLayoutAndDescriptorFromTheModuleInitializer()
    {
        ProtocolDecl Protocol(ModuleDecl module, string name, bool classBound, params string[] inherited) => new()
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}P",
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            GenericSignature = null,
            AssociatedTypes = new List<AssociatedTypeDecl>(),
            InheritedProtocols = inherited.Select(i => new NamedTypeSpec(i)).ToList(),
            IsClassBound = classBound,
            HasSelfRequirement = false,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            ParentDecl = module,
            ModuleDecl = module,
        };
        var (csOutput, _) = EmitModuleWithDependencies("TestModule", new List<string>(),
            customizeModule: module =>
            {
                foreach (var protocol in new[]
                {
                    Protocol(module, "Base", classBound: false),
                    Protocol(module, "Refined", classBound: false, "TestModule.Base"),
                    Protocol(module, "Bound", classBound: true),
                })
                {
                    module.Protocols.Add(protocol);
                    module.Types.Add(protocol);
                }
            },
            registerModuleTypes: module =>
            {
                foreach (var (name, flags) in new[]
                {
                    ("Base", TypeRecordFlags.None),
                    ("Refined", TypeRecordFlags.None),
                    ("Bound", TypeRecordFlags.ClassBound),
                })
                {
                    var swiftName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}");
                    module.RegisterType(swiftName, new TypeRecord
                    {
                        CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", $"I{name}"),
                        SwiftTypeName = swiftName,
                        Kind = TypeRecordKind.Protocol,
                        Flags = flags,
                        MetadataAccessor = string.Empty,
                        ProtocolDescriptorSymbol = $"$s10TestModule{name.Length}{name}Mp",
                    });
                }
            });

        var registrations = csOutput.Split('\n')
            .Where(line => line.Contains("SwiftProtocolRegistry.Register"))
            .Select(line => line.Trim())
            .ToList();
        Assert.Contains(registrations, line =>
            line.Contains("typeof(global::TestModule.IBase), typeof(global::TestModule.SwiftInterop.BaseProxy), false, \"/fake/path\", \"$s10TestModule4BaseMp\")"));
        Assert.Contains(registrations, line =>
            line.Contains("typeof(global::TestModule.IRefined), typeof(global::TestModule.SwiftInterop.RefinedProxy), false, \"/fake/path\", \"$s10TestModule7RefinedMp\")"));
        Assert.Contains(registrations, line =>
            line.Contains("typeof(global::TestModule.IBound), typeof(global::TestModule.SwiftInterop.BoundProxy), true, \"/fake/path\", \"$s10TestModule5BoundMp\")"));
        // Registration is managed-only and best-effort, like the initializer's other registrations.
        Assert.All(registrations, line => Assert.StartsWith("try {", line));
    }

    [Theory]
    [InlineData("SB0004")]
    [InlineData("SB0010")]
    public void EmittedFilePreamble_LetsTheBindingReferenceItsOwnMarkedInterfaces(string diagnosticId)
    {
        // A requirement of one protocol can name another protocol whose interface carries a
        // consumer-facing [Obsolete] marker (every member skipped, or never called back). The binding's
        // own signature has to compile under warnings-as-errors; the marker still reaches consumers
        // from metadata.
        var (csOutput, _) = EmitModuleWithDependencies("TestModule", new List<string>());
        var preamble = string.Join("\n", csOutput.Split('\n').TakeWhile(line => !line.StartsWith("using ")));
        var source = preamble + $$"""

            [System.Obsolete("marked", DiagnosticId = "{{diagnosticId}}")]
            public interface IMarked { }

            public interface IClient
            {
                IMarked Fetch();
                void Submit(IMarked request);
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("MarkerReferences" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable,
                generalDiagnosticOption: ReportDiagnostic.Error));

        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();

        Assert.True(errors.Count == 0, string.Join("\n", errors));
    }

    #endregion
}
