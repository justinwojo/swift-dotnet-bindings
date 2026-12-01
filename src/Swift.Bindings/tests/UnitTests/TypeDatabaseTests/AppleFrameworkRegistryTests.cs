// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Linq;
using BindingsGeneration.ObjC;
using Xunit;

namespace BindingsGeneration.Tests;

public class AppleFrameworkRegistryTests
{
    /// <summary>
    /// Reads every <c>platformUnavailable</c> annotation straight from the embedded
    /// apple-frameworks.json the registry itself loads, so platform-availability tests
    /// stay exhaustive by construction instead of drifting against a hand-maintained
    /// list (the original WebKit/tvOS gap was added to the JSON but not to the tests).
    /// Returns distinct (module, platformString) pairs exactly as declared.
    /// </summary>
    private static List<(string Module, string Platform)> ReadPlatformUnavailableAnnotations()
    {
        using var stream = typeof(AppleFrameworkRegistry).Assembly
            .GetManifestResourceStream("Swift.Bindings.Data.apple-frameworks.json");
        Assert.NotNull(stream);
        using var doc = System.Text.Json.JsonDocument.Parse(stream!);

        var result = new List<(string, string)>();
        Assert.True(doc.RootElement.TryGetProperty("frameworks", out var frameworks),
            "apple-frameworks.json must have a top-level 'frameworks' array");
        foreach (var def in frameworks.EnumerateArray())
        {
            if (!def.TryGetProperty("module", out var moduleEl)) continue;
            var module = moduleEl.GetString();
            if (string.IsNullOrEmpty(module)) continue;
            if (!def.TryGetProperty("platformUnavailable", out var puEl) ||
                puEl.ValueKind != System.Text.Json.JsonValueKind.Array) continue;
            foreach (var p in puEl.EnumerateArray())
            {
                var platform = p.GetString();
                if (!string.IsNullOrEmpty(platform))
                    result.Add((module!, platform!));
            }
        }
        return result.Distinct().ToList();
    }

    // --- IsAutoBridgeModule ---

    [Fact]
    public void IsAutoBridgeModule_ReturnsExpected()
    {
        (string module, bool expected)[] cases =
        [
            ("CoreAnimation", false),  // NOT in auto-bridge (it's a .NET namespace, not a Swift module)
            ("Metal", false),          // NOT in auto-bridge
            ("GameController", false), // OptionalFallback only — auto-bridge too risky without full ValueTypes coverage
            ("Network", false),        // OptionalFallback only — too many nested value types
            ("SwiftUI", false),        // Unsupported, not auto-bridge
            ("MyCustomLib", false),
            ("", false),
        ];

        Assert.All(cases, entry =>
        {
            var (module, expected) = entry;
            Assert.Equal(expected, AppleFrameworkRegistry.IsAutoBridgeModule(module));
        });
    }

    // --- IsOptionalFallbackModule ---

    [Fact]
    public void IsOptionalFallbackModule_ReturnsExpected()
    {
        (string module, bool expected)[] cases =
        [
            ("SwiftUI", false),        // Unsupported
            ("Swift", false),
            ("MyCustomLib", false),
            ("", false),
        ];

        Assert.All(cases, entry =>
        {
            var (module, expected) = entry;
            Assert.Equal(expected, AppleFrameworkRegistry.IsOptionalFallbackModule(module));
        });
    }

    // --- IsUnsupportedModule ---

    [Fact]
    public void IsUnsupportedModule_ReturnsExpected()
    {
        (string module, bool expected)[] cases =
        [
            ("AppIntents", false),
            ("Foundation", false),
            ("UIKit", false),
            ("", false),
        ];

        Assert.All(cases, entry =>
        {
            var (module, expected) = entry;
            Assert.Equal(expected, AppleFrameworkRegistry.IsUnsupportedModule(module));
        });
    }

    // --- IsKnownValueType ---

    [Fact]
    public void IsKnownValueType_ReturnsExpected()
    {
        (string name, bool expected)[] cases =
        [
            ("NaturalLanguage.NLLanguage", false),
            ("NaturalLanguage.NLTagScheme", false),
            ("CoreMotion.CMMotionManager", false),
            ("CoreMotion.CMGyroData", false),
            ("simd.simd_float2x2", true),
            ("simd.simd_float3x3", true),
            ("simd.simd_float4x4", true),
            ("simd.simd_double4x4", true),
            ("simd.simd_double2", true),
            ("simd.simd_quatf", true),
            ("simd.simd_quatd", true),
            ("simd.simd_int4", true),
            ("simd.simd_uint3", true),
            ("simd.simd_packed_float4", true),
            ("simd.float4x4", true),
            ("PassKit.PKPayment", false),   // Class (NSObject subclass)
            ("UIKit.UIImage", false),       // Class, not value type
            ("Foundation.NSObject", false),  // Class
            ("Unknown.Type", false),
            ("", false),
        ];

        Assert.All(cases, entry =>
        {
            var (name, expected) = entry;
            Assert.Equal(expected, AppleFrameworkRegistry.IsKnownValueType(name));
        });
    }

    [Fact]
    public void IsValueTypesOnlyModule_ReturnsExpected()
    {
        (string moduleName, bool expected)[] cases =
        [
            ("simd", true),      // wired up in apple-frameworks.json
            ("CoreMotion", false),  // autoBridge with a per-type valueTypes list, not value-types-only
            ("UIKit", false),       // real ObjC classes
            ("Unknown", false),
            ("", false),
        ];

        Assert.All(cases, entry =>
        {
            var (moduleName, expected) = entry;
            Assert.Equal(expected, AppleFrameworkRegistry.IsValueTypesOnlyModule(moduleName));
        });
    }

    [Fact]
    public void IsObjCBridgedTypeName_ValueTypesOnlyModule_NeverBridges()
    {
        // Regression guard for the RealityFoundation simd_float2x2 CS0246: a valueTypesOnly
        // module must never produce an ObjC-bridged record, even for a type that is neither
        // hand-listed nor mapped in SimdDatabase.xml (the integer/packed vectors). Without the
        // module flag these would fall through autoBridge → ObjCBridgingStrategy → bogus class.
        Assert.False(AppleFrameworkRegistry.IsObjCBridgedTypeName("simd", "simd.simd_float2x2"));
        Assert.False(AppleFrameworkRegistry.IsObjCBridgedTypeName("simd", "simd.simd_int4"));
        Assert.False(AppleFrameworkRegistry.IsObjCBridgedTypeName("simd", "simd.simd_packed_float4"));
    }

    // --- MapModuleToNetNamespace ---

    [Fact]
    public void MapModuleToNetNamespace_ReturnsExpected()
    {
        (string input, string expected)[] cases =
        [
            ("ObjectiveC", "Foundation"),
            ("QuartzCore", "CoreAnimation"),
            ("Dispatch", "CoreFoundation"),
            ("AVFAudio", "AVFoundation"),
            ("Foundation", "Foundation"),     // No remap — pass through
            ("UIKit", "UIKit"),               // No remap — pass through
            ("MyModule", "MyModule"),          // Unknown — pass through
            ("", ""),
        ];

        Assert.All(cases, entry =>
        {
            var (input, expected) = entry;
            Assert.Equal(expected, AppleFrameworkRegistry.MapModuleToNetNamespace(input));
        });
    }

    // --- TryResolveFrameworkNamespaceFromHeaderPath ---

    [Theory]
    // A framework whose .framework dir name IS the .NET namespace.
    [InlineData(
        "/Applications/Xcode.app/Contents/Developer/Platforms/iPhoneOS.platform/Developer/SDKs/iPhoneOS.sdk/System/Library/Frameworks/StoreKit.framework/Headers/SKPaymentTransaction.h",
        "StoreKit")]
    // The remap proof: QuartzCore.framework provenance → CoreAnimation .NET namespace.
    [InlineData(
        "/SDKs/iPhoneOS.sdk/System/Library/Frameworks/QuartzCore.framework/Headers/CALayer.h",
        "CoreAnimation")]
    // Embedded framework: the immediately-owning (last) .framework wins.
    [InlineData(
        "/SDKs/iPhoneOS.sdk/.../Outer.framework/Frameworks/StoreKit.framework/Headers/SKProduct.h",
        "StoreKit")]
    public void TryResolveFrameworkNamespaceFromHeaderPath_DerivesNamespace(string headerPath, string expected)
    {
        Assert.True(AppleFrameworkRegistry.TryResolveFrameworkNamespaceFromHeaderPath(headerPath, out var ns));
        Assert.Equal(expected, ns);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    // Runtime headers under /usr/include have no .framework segment → no derivable namespace.
    [InlineData("/Applications/Xcode.app/.../usr/include/objc/NSObject.h")]
    public void TryResolveFrameworkNamespaceFromHeaderPath_NoFramework_ReturnsFalse(string headerPath)
    {
        Assert.False(AppleFrameworkRegistry.TryResolveFrameworkNamespaceFromHeaderPath(headerPath, out var ns));
        Assert.Equal("", ns);
    }

    // --- MapModuleToCompileImport ---

    [Fact]
    public void MapModuleToCompileImport_ReturnsExpected()
    {
        (string input, string expected)[] cases =
        [
            ("RealityFoundation", "RealityKit"),  // @_implementationOnly umbrella remap
            ("RealityKit", "RealityKit"),         // No remap — pass through
            ("UIKit", "UIKit"),                   // No remap — pass through
            ("Foundation", "Foundation"),         // No remap — pass through
            ("MyCustomLib", "MyCustomLib"),       // Unknown — pass through
            ("", ""),
        ];

        Assert.All(cases, entry =>
        {
            var (input, expected) = entry;
            Assert.Equal(expected, AppleFrameworkRegistry.MapModuleToCompileImport(input));
        });
    }

    [Fact]
    public void MapModuleToCompileImport_DoesNotAffectNetNamespace()
    {
        // The compile-import remap must NOT bleed into namespace remapping —
        // RealityFoundation's .NET namespace stays "RealityFoundation".
        Assert.Equal("RealityFoundation", AppleFrameworkRegistry.MapModuleToNetNamespace("RealityFoundation"));
    }

    // --- GetCompileImportSourceModules ---

    [Fact]
    public void GetCompileImportSourceModules_ReturnsRegisteredSources()
    {
        // Reverse direction of MapModuleToCompileImport: "RealityKit" is the umbrella;
        // RealityFoundation declares it as compileImportModule, so the source list must
        // contain RealityFoundation (and only that, for the current data file).
        var sources = AppleFrameworkRegistry.GetCompileImportSourceModules("RealityKit");
        Assert.Contains("RealityFoundation", sources);
    }

    [Theory]
    [InlineData("RealityFoundation")]   // Source side, not the umbrella
    [InlineData("UIKit")]               // No compile-import relationship
    [InlineData("MyCustomLib")]         // Unknown module
    [InlineData("")]                    // Empty input
    public void GetCompileImportSourceModules_ReturnsEmpty_ForNonUmbrellaModule(string module)
    {
        var sources = AppleFrameworkRegistry.GetCompileImportSourceModules(module);
        Assert.Empty(sources);
    }

    // --- MapModulesInString ---

    [Fact]
    public void MapModulesInString_ReturnsExpected()
    {
        (string input, string expected)[] cases =
        [
            ("QuartzCore.CATransform3D", "CoreAnimation.CATransform3D"),
            ("ObjectiveC.NSObject", "Foundation.NSObject"),
            ("Dispatch.DispatchQueue", "CoreFoundation.DispatchQueue"),
            ("AVFAudio.AVAudioSession", "AVFoundation.AVAudioSession"),
            ("Foundation.NSString", "Foundation.NSString"),  // No change
            ("UIKit.UIView", "UIKit.UIView"),                // No change
            ("", ""),
        ];

        Assert.All(cases, entry =>
        {
            var (input, expected) = entry;
            Assert.Equal(expected, AppleFrameworkRegistry.MapModulesInString(input));
        });
    }

    [Fact]
    public void MapModulesInString_MultipleReplacements()
    {
        var input = "QuartzCore.CALayer, ObjectiveC.NSObject";
        var result = AppleFrameworkRegistry.MapModulesInString(input);
        Assert.Contains("CoreAnimation.CALayer", result);
        Assert.Contains("Foundation.NSObject", result);
        Assert.DoesNotContain("QuartzCore.", result);
        Assert.DoesNotContain("ObjectiveC.", result);
    }

    // --- TryGetNetTypeName ---

    [Fact]
    public void TryGetNetTypeName_UnknownType_ReturnsFalse()
    {
        string[] cases =
        [
            "Foundation.NSObject",
            "UIKit.UIView",
            "Unknown.SomeType",
            "",
        ];

        Assert.All(cases, swiftName =>
        {
            Assert.False(AppleFrameworkRegistry.TryGetNetTypeName(swiftName, out _));
        });
    }

    // --- IsPointerType ---

    [Fact]
    public void IsPointerType_ReturnsExpected()
    {
        (string name, bool expected)[] cases =
        [
            ("Swift.OpaquePointer", true),
            ("Swift.UnsafePointer", true),
            ("Swift.UnsafeMutablePointer", true),
            ("Swift.UnsafeRawPointer", true),
            ("Swift.UnsafeMutableRawPointer", true),
            ("Builtin.RawPointer", true),
            ("Swift.Int", false),
            ("Foundation.NSObject", false),
            ("", false),
        ];

        Assert.All(cases, entry =>
        {
            var (name, expected) = entry;
            Assert.Equal(expected, AppleFrameworkRegistry.IsPointerType(name));
        });
    }

    // --- IsNestedType ---

    [Fact]
    public void IsNestedType_ReturnsExpected()
    {
        (string name, bool expected)[] cases =
        [
            ("Foundation.URLSessionWebSocketTask.CloseCode", true),
            ("Foundation.NSAttributedString.Key", true),
            ("UIKit.UIView.ContentMode", true),
            ("UIKit.UIControl.State", true),
            // NS_TYPED_ENUM string keys are nested, so the ObjC-class element fallback (which excludes
            // nested names) cannot reach them — their binding comes from a UIKitDatabase.xml record.
            ("UIKit.UIApplication.LaunchOptionsKey", true),
            ("UIKit.UIApplication.OpenURLOptionsKey", true),
            ("Foundation.NSObject", false),   // One dot — not nested
            ("UIKit.UIView", false),
            ("NoModule", false),               // No dots
            ("", false),
        ];

        Assert.All(cases, entry =>
        {
            var (name, expected) = entry;
            Assert.Equal(expected, AppleFrameworkRegistry.IsNestedType(name));
        });
    }

    // --- IsKnownObjCRootClass ---

    [Fact]
    public void IsKnownObjCRootClass_ReturnsExpected()
    {
        (string name, bool expected)[] cases =
        [
            ("NSObject", true),
            ("NSProxy", true),
            ("NSString", false),
            ("UIView", false),
            ("", false),
        ];

        Assert.All(cases, entry =>
        {
            var (name, expected) = entry;
            Assert.Equal(expected, AppleFrameworkRegistry.IsKnownObjCRootClass(name));
        });
    }

    // --- IsModuleAvailableOnPlatform ---

    [Fact]
    public void IsModuleAvailableOnPlatform_ReturnsExpected()
    {
        (string module, ApplePlatform platform, bool expected)[] cases =
        [
            // tvOS: UI-interactive and hardware frameworks unavailable
            ("ContactsUI", ApplePlatform.tvOS, false),
            ("EventKitUI", ApplePlatform.tvOS, false),
            ("MessageUI", ApplePlatform.tvOS, false),
            ("SafariServices", ApplePlatform.tvOS, false),
            ("IntentsUI", ApplePlatform.tvOS, false),
            ("CoreNFC", ApplePlatform.tvOS, false),
            ("ARKit", ApplePlatform.tvOS, false),
            // tvOS: WebKit.framework does not ship there (kitchen-sink ApiDefinition using)
            ("WebKit", ApplePlatform.tvOS, false),
            // tvOS: core frameworks still available
            ("UIKit", ApplePlatform.tvOS, true),
            ("Foundation", ApplePlatform.tvOS, true),
            ("AVFoundation", ApplePlatform.tvOS, true),
            // WebKit IS available everywhere except tvOS
            ("WebKit", ApplePlatform.iOS, true),
            ("WebKit", ApplePlatform.macOS, true),
            ("WebKit", ApplePlatform.MacCatalyst, true),
            // macOS: UIKit and mobile-only frameworks unavailable
            ("UIKit", ApplePlatform.macOS, false),
            ("HealthKit", ApplePlatform.macOS, false),
            ("HomeKit", ApplePlatform.macOS, false),
            ("ARKit", ApplePlatform.macOS, false),
            // macOS: AppKit and core frameworks available
            ("AppKit", ApplePlatform.macOS, true),
            ("Foundation", ApplePlatform.macOS, true),
            ("CoreML", ApplePlatform.macOS, true),
            // iOS: everything available
            ("UIKit", ApplePlatform.iOS, true),
            ("AppKit", ApplePlatform.iOS, true),
            ("ARKit", ApplePlatform.iOS, true),
            // MacCatalyst: both UIKit and AppKit available
            ("UIKit", ApplePlatform.MacCatalyst, true),
            ("AppKit", ApplePlatform.MacCatalyst, true),
            // MacCatalyst: frameworks the Mac itself lacks are absent there too — the OpenGLES/EAGLContext
            // namespace and ARKit/CarPlay are all missing from Microsoft.MacCatalyst (verified against the
            // ref assembly), unlike the UIKit family Catalyst brings across. OpenGLES is the multi-TFM
            // PackGate Catalyst-slice CS0246; ARKit/CarPlay share the shape via the provenance-additive using.
            ("OpenGLES", ApplePlatform.MacCatalyst, false),
            ("ARKit", ApplePlatform.MacCatalyst, false),
            ("CarPlay", ApplePlatform.MacCatalyst, false),
            // OpenGLES cross-platform matrix: present on iOS/tvOS, absent on the two Mac-derived platforms.
            ("OpenGLES", ApplePlatform.iOS, true),
            ("OpenGLES", ApplePlatform.tvOS, true),
            ("OpenGLES", ApplePlatform.macOS, false),
            // Unknown modules default to available (conservative)
            ("MyCustomLib", ApplePlatform.tvOS, true),
            ("MyCustomLib", ApplePlatform.macOS, true),
            ("MyCustomLib", ApplePlatform.MacCatalyst, true),
        ];

        Assert.All(cases, entry =>
        {
            var (module, platform, expected) = entry;
            Assert.Equal(expected, AppleFrameworkRegistry.IsModuleAvailableOnPlatform(module, platform));
        });
    }

    [Fact]
    public void IsModuleAvailableOnPlatform_NullPlatform_AlwaysReturnsTrue()
    {
        // Null platform = iOS default assumption, all modules available
        Assert.True(AppleFrameworkRegistry.IsModuleAvailableOnPlatform("UIKit", null));
        Assert.True(AppleFrameworkRegistry.IsModuleAvailableOnPlatform("AppKit", null));
        Assert.True(AppleFrameworkRegistry.IsModuleAvailableOnPlatform("ContactsUI", null));
    }

    [Fact]
    public void PlatformUnavailableModules_AreKnownFrameworks()
    {
        // Every module the JSON marks platformUnavailable must be a framework the generator
        // actually handles, not a typo / stale module. A framework is "handled" either by being
        // type-bridged (AutoBridge or OptionalFallback) OR by being referenced in the
        // ObjCUsingsEmitter using-headers, where its `using` resolves platform types the binding
        // emits by name (e.g. OpenGLES, whose EAGLContext is emitted by name and resolved against
        // the .NET SDK's OpenGLES binding rather than type-bridged by us). The availability
        // annotation is load-bearing for the second case too — it gates the `using` off platforms
        // where the framework is absent (OpenGLES on macOS). Derived from the JSON so a new
        // annotation is covered automatically rather than silently escaping this invariant against
        // a hand-kept list; a genuine typo is in NEITHER set and still fails.
        var annotations = ReadPlatformUnavailableAnnotations();
        Assert.NotEmpty(annotations);

        foreach (var module in annotations.Select(a => a.Module).Distinct())
        {
            Assert.True(
                AppleFrameworkRegistry.IsAutoBridgeModule(module) ||
                AppleFrameworkRegistry.IsOptionalFallbackModule(module) ||
                ObjCUsingsEmitter.ReferencedAppleFrameworkModules.Contains(module),
                $"platformUnavailable module '{module}' should be in the AutoBridge or " +
                $"OptionalFallback set, or referenced by ObjCUsingsEmitter — annotating " +
                $"availability for a framework we don't handle (or a typo'd module name) is " +
                $"almost certainly a mistake.");
        }
    }

    // --- Cross-cutting consistency checks ---

    [Fact]
    public void AllTypeNameRemaps_HaveConsistentModuleQualification()
    {
        // Every key in TypeNameRemaps should be module-qualified (contain at least one dot)
        // This test uses TryGetNetTypeName to probe known entries
        var knownKeys = new[]
        {
            "Foundation.Bundle", "Foundation.URLSession", "QuartzCore.CATransform3D",
            "UIKit.UIView.ContentMode", "AVFoundation.AVCaptureDevice.FocusMode",
        };

        foreach (var key in knownKeys)
        {
            Assert.True(key.Contains('.'), $"Key '{key}' should be module-qualified");
            Assert.True(AppleFrameworkRegistry.TryGetNetTypeName(key, out var netName),
                $"Key '{key}' should have a net type name mapping");
            Assert.True(netName.Contains('.'), $"Net name '{netName}' for '{key}' should be module-qualified");
        }
    }

    [Fact]
    public void QuartzCore_ValueTypes_MatchXmlEntries()
    {
        // The genuine OptionSet/struct value types remain blittable and map to the
        // CoreAnimation namespace. The NSString-typedef RawRepresentable structs
        // (CAContentsFormat, CACornerCurve, ...) are NOT value types — reclassified
        // as Foundation.NSString-bridged classes; see JsonLoaded_AllTypeNameRemaps_ArePresent.
        var quartzCoreTypes = new[]
        {
            "QuartzCore.CATransform3D", "QuartzCore.CACornerMask",
            "QuartzCore.CAEdgeAntialiasingMask", "QuartzCore.CAAutoresizingMask",
        };

        foreach (var typeName in quartzCoreTypes)
        {
            Assert.True(AppleFrameworkRegistry.IsKnownValueType(typeName),
                $"'{typeName}' should be a known value type");
            Assert.True(AppleFrameworkRegistry.TryGetNetTypeName(typeName, out var netName),
                $"'{typeName}' should have a net type name mapping");
            Assert.StartsWith("CoreAnimation.", netName);
        }

        // The reclassified NSString-typedefs must NOT be value types any more.
        foreach (var nsStringTypedef in new[]
        {
            "QuartzCore.CAContentsFormat", "QuartzCore.CACornerCurve",
            "QuartzCore.CAGradientLayerType", "QuartzCore.CATextLayerAlignmentMode",
            "QuartzCore.CATextLayerTruncationMode", "QuartzCore.CAScroll",
            "QuartzCore.CADynamicRange", "QuartzCore.CAToneMapMode",
        })
        {
            Assert.False(AppleFrameworkRegistry.IsKnownValueType(nsStringTypedef),
                $"'{nsStringTypedef}' is an NSString-bridged class, not a value type");
        }
    }

    [Fact]
    public void ModuleNamespaceRemaps_AreReflectedInMapModulesInString()
    {
        // Verify that MapModulesInString applies all known module remaps
        Assert.Equal("CoreAnimation.X", AppleFrameworkRegistry.MapModulesInString("QuartzCore.X"));
        Assert.Equal("Foundation.X", AppleFrameworkRegistry.MapModulesInString("ObjectiveC.X"));
        Assert.Equal("CoreFoundation.X", AppleFrameworkRegistry.MapModulesInString("Dispatch.X"));
        Assert.Equal("AVFoundation.X", AppleFrameworkRegistry.MapModulesInString("AVFAudio.X"));
    }

    // --- JSON Data Completeness Tests ---
    // These tests verify that all data from the original hardcoded implementation
    // is correctly loaded from JSON embedded resources.

    [Fact]
    public void JsonLoaded_AllAutoBridgeModules_ArePresent()
    {
        // All auto-bridge modules from apple-frameworks.json
        var expectedModules = new[]
        {
            "Foundation", "UIKit", "AppKit", "CoreImage", "CoreData",
            "WebKit", "SceneKit", "SpriteKit", "ARKit", "RealityKit",
            "AVFoundation", "Photos", "PhotosUI", "Contacts", "ContactsUI",
            "EventKit", "EventKitUI", "HealthKit", "HomeKit", "CloudKit",
            "StoreKit", "PDFKit", "SafariServices",
            "AuthenticationServices", "CoreBluetooth", "CoreSpotlight",
            "CoreML", "Vision", "NaturalLanguage", "SoundAnalysis", "Speech",
            "MultipeerConnectivity", "UserNotifications", "NetworkExtension",
            "Intents", "IntentsUI", "QuartzCore", "AVFAudio",
            "CoreLocation", "MapKit", "Matter", "PassKit",
        };

        Assert.All(expectedModules, module =>
            Assert.True(AppleFrameworkRegistry.IsAutoBridgeModule(module),
                $"IsAutoBridgeModule('{module}') should be true."));
    }

    [Fact]
    public void JsonLoaded_AllOptionalFallbackModules_ArePresent()
    {
        // All optional fallback modules from the original hardcoded set
        var expectedModules = new[]
        {
            "CoreAnimation", "CoreBluetooth", "CoreLocation", "CoreMedia", "CoreML",
            "CoreMotion", "MapKit", "Matter", "Metal", "MetalKit", "PassKit", "PhotosUI",
            "QuartzCore", "SceneKit", "SpriteKit", "StoreKit", "WebKit",
            "ARKit", "RealityKit", "GameKit", "HealthKit", "HomeKit",
            "AuthenticationServices", "LocalAuthentication", "NaturalLanguage",
            "NetworkExtension", "UserNotifications", "Vision", "Intents",
            "EventKit", "Contacts", "MediaPlayer", "MultipeerConnectivity",
            "CoreNFC", "CarPlay", "ClassKit", "CloudKit", "CoreData",
            "CoreImage", "CoreSpotlight", "CoreTelephony", "FileProvider",
            "MessageUI", "SafariServices", "Social", "WatchConnectivity",
            "UIKit", "Foundation",
            "AppKit", "AVFoundation", "AVFAudio", "Photos", "SoundAnalysis", "Speech",
            "PDFKit", "ContactsUI", "EventKitUI", "IntentsUI",
            "GameController", "Network",
        };

        Assert.All(expectedModules, module =>
            Assert.True(AppleFrameworkRegistry.IsOptionalFallbackModule(module),
                $"IsOptionalFallbackModule('{module}') should be true."));
    }

    [Fact]
    public void JsonLoaded_AllUnsupportedModules_ArePresent()
    {
        var expectedModules = new[]
        {
            "SwiftUI", "SwiftUICore", "XCTest", "Combine", "_Concurrency",
            "Observation", "WidgetKit", "Charts", "TipKit",
        };

        foreach (var module in expectedModules)
        {
            Assert.True(AppleFrameworkRegistry.IsUnsupportedModule(module),
                $"Unsupported module '{module}' should be present");
        }
    }

    [Fact]
    public void JsonLoaded_AllValueTypes_ArePresent()
    {
        // Complete set of value types from the original hardcoded data
        var expectedValueTypes = new[]
        {
            // UIKit
            "UIKit.UIEdgeInsets", "UIKit.UIOffset", "UIKit.UIFloatRange",
            "UIKit.NSDirectionalEdgeInsets",
            "UIKit.UIView.ContentMode", "UIKit.UIControl.State", "UIKit.UIControl.Event",
            "UIKit.UIAccessibilityCustomRotor.Direction",
            "UIKit.UIAccessibilityTraits",
            "UIKit.UIBarStyle", "UIKit.UIKeyboardAppearance", "UIKit.UITextField.ViewMode",
            "UIKit.UIControl.ContentVerticalAlignment", "UIKit.UIActivityIndicatorView.Style",
            "UIKit.UIBlurEffect.Style", "UIKit.UILayoutPriority",
            "UIKit.NSTextAlignment", "UIKit.NSWritingDirection",
            "UIKit.UIKeyboardType", "UIKit.UITextLayoutDirection",
            "UIKit.UIUserInterfaceLayoutDirection",
            "UIKit.UIImage.RenderingMode", "UIKit.UIImage.ResizingMode",
            "UIKit.UIImage.SymbolScale", "UIKit.UIImage.SymbolWeight",
            "UIKit.UIView.AnimationOptions", "UIKit.UIView.AutoresizingMask",
            "UIKit.UIView.AnimationCurve",
            "UIKit.UIRectEdge", "UIKit.UIRectCorner",
            "UIKit.UIInterfaceOrientation", "UIKit.UIInterfaceOrientationMask",
            "UIKit.UIUserInterfaceIdiom", "UIKit.UIUserInterfaceStyle",
            "UIKit.UISemanticContentAttribute",
            "UIKit.UIControl.ContentHorizontalAlignment",
            "UIKit.NSLineBreakMode",
            "UIKit.UITextAutocapitalizationType", "UIKit.UITextAutocorrectionType",
            "UIKit.UITextSpellCheckingType", "UIKit.UIReturnKeyType",
            "UIKit.UIDataDetectorTypes",
            "UIKit.UITableView.Style", "UIKit.UITextField.DidEndEditingReason",
            "UIKit.UISwipeGestureRecognizer.Direction",
            "UIKit.UICollectionView.ScrollDirection", "UIKit.UICollectionView.ScrollPosition",
            "UIKit.UITableViewCell.CellStyle", "UIKit.UITableViewCell.SelectionStyle",
            "UIKit.UITableViewCell.AccessoryType", "UIKit.UITableViewCell.EditingStyle",
            "UIKit.UITableView.RowAnimation", "UIKit.UITableView.ScrollPosition",
            "UIKit.UIScrollView.IndicatorStyle", "UIKit.UIScrollView.KeyboardDismissMode",
            "UIKit.UIScrollView.ContentInsetAdjustmentBehavior",
            "UIKit.UIStackView.Alignment", "UIKit.UIStackView.Distribution",
            "UIKit.UINavigationController.Operation",
            "UIKit.UINavigationItem.LargeTitleDisplayMode",
            "UIKit.UIPageViewController.NavigationDirection",
            "UIKit.UIPageViewController.NavigationOrientation",
            "UIKit.UIPageViewController.SpineLocation",
            "UIKit.UIPageViewController.TransitionStyle",
            "UIKit.UIGestureRecognizer.State",
            "UIKit.UIModalPresentationStyle", "UIKit.UIModalTransitionStyle",
            "UIKit.UIStatusBarStyle", "UIKit.UIStatusBarAnimation",
            "UIKit.UIBarPosition",
            "UIKit.UITabBarItem.SystemItem", "UIKit.UIBarButtonItem.SystemItem",
            "UIKit.UIBarButtonItem.Style",
            "UIKit.UIDatePicker.Mode",
            "UIKit.UIAlertController.Style", "UIKit.UIAlertAction.Style",
            "UIKit.NSUnderlineStyle",
            "UIKit.UIFont.TextStyle", "UIKit.UIFont.Weight",
            "UIKit.UIContentSizeCategory",
            "UIKit.NSLayoutConstraint.Relation", "UIKit.NSParagraphStyle.LineBreakStrategy",
            // AVFoundation
            "AVFoundation.AVAudioFramePosition", "AVFoundation.AVAudioFrameCount",
            "AVFoundation.AVAudioPacketCount", "AVFoundation.AVAudioChannelCount",
            "AVFoundation.AVCaptureVideoOrientation",
            "AVFoundation.AVCaptureSession.Preset",
            "AVFoundation.AVCaptureDevice.AutoFocusRangeRestriction",
            "AVFoundation.AVCaptureDevice.FocusMode",
            // AVCaptureDevice.DeviceType / AVMediaType / AVFileType / AVLayerVideoGravity are
            // NSString-typedef RawRepresentable structs — reclassified as
            // Foundation.NSString-bridged classes, no longer value types.
            "AVFoundation.AVCaptureDevice.Position",
            "AVFoundation.AVCaptureDevice.FlashMode", "AVFoundation.AVCaptureDevice.TorchMode",
            "AVFoundation.AVPlayer.TimeControlStatus", "AVFoundation.AVPlayer.Status",
            "AVFoundation.AVPlayerItem.Status",
            // CoreData
            "CoreData.NSFetchRequestResultType",
            // SceneKit
            "SceneKit.SCNVector3", "SceneKit.SCNVector4", "SceneKit.SCNMatrix4",
            // MapKit
            "MapKit.MKCoordinateRegion", "MapKit.MKCoordinateSpan",
            "MapKit.MKMapRect", "MapKit.MKMapPoint", "MapKit.MKMapSize",
            "MapKit.MKDirectionsTransportType",
            // ARKit
            "ARKit.ARRaycastQuery",
            // Class-bridging these nested enums invents ARRaycastQueryTarget and causes CS0234 on RealityKit's raycast surface.
            "ARKit.ARRaycastQuery.Target",
            "ARKit.ARRaycastQuery.TargetAlignment",
            "ARKit.ARHitTestResult.ResultType",
            // Foundation
            "Foundation.Data", "Foundation.URL", "Foundation.UUID", "Foundation.IndexPath",
            "Foundation.URLError", "Foundation.URLError.Code",
            "Foundation.URLComponents", "Foundation.URLQueryItem", "Foundation.URLRequest",
            "Foundation.DateInterval", "Foundation.Calendar", "Foundation.Locale",
            "Foundation.TimeZone", "Foundation.Notification", "Foundation.Notification.Name",
            "Foundation.Measurement", "Foundation.PersonNameComponents",
            "Foundation.CharacterSet", "Foundation.Decimal", "Foundation.NSRange",
            "Foundation.Date", "Foundation.DateComponents", "Foundation.IndexSet",
            "Foundation.Selector", "Foundation.ComparisonResult",
            "Foundation._NSRange",
            "Foundation.JSONEncoder", "Foundation.JSONDecoder",
            "Foundation.PropertyListEncoder", "Foundation.PropertyListDecoder",
            // Foundation Swift-overlay classes routed to NSObject (no managed Foundation.NS* binding).
            // Each must be in valueTypes so AppleFrameworkRegistry.IsObjCBridgedTypeName returns false
            // for them; the actual NSObject TypeRecord comes from FoundationDatabase.xml.
            "Foundation.ByteCountFormatter", "Foundation.DateComponentsFormatter",
            "Foundation.DateIntervalFormatter", "Foundation.DistributedNotificationCenter",
            "Foundation.EnergyFormatter", "Foundation.FileWrapper",
            "Foundation.Host", "Foundation.ISO8601DateFormatter",
            "Foundation.LengthFormatter", "Foundation.ListFormatter",
            "Foundation.MassFormatter", "Foundation.MeasurementFormatter",
            "Foundation.MessagePort", "Foundation.NetService", "Foundation.NetServiceBrowser",
            "Foundation.NotificationQueue", "Foundation.PersonNameComponentsFormatter",
            "Foundation.Pipe", "Foundation.Port", "Foundation.PortMessage",
            "Foundation.Process", "Foundation.PropertyListSerialization",
            "Foundation.RelativeDateTimeFormatter", "Foundation.SocketPort",
            "Foundation.UnitConverter", "Foundation.UnitConverterLinear",
            "Foundation.ValueTransformer",
            "Foundation.XMLDocument", "Foundation.XMLDTD", "Foundation.XMLDTDNode",
            "Foundation.XMLElement", "Foundation.XMLNode",
            "Foundation.NSNotification.Name", "Foundation.objc_AssociationPolicy",
            "Foundation.XMLParser",
            "Foundation.URLSessionWebSocketTask.CloseCode",
            "Foundation.JSONSerialization.ReadingOptions",
            "Foundation.JSONSerialization.WritingOptions",
            "Foundation.Stream.Event",
            "Foundation.Operation.QueuePriority",
            "Foundation.URLCredential.Persistence",
            "Foundation.URLSession.ResponseDisposition",
            "Foundation.URLSession.AuthChallengeDisposition",
            "Foundation.RunLoop.Mode",
            "Foundation.FileAttributeKey",
            "Foundation.NSData.WritingOptions",
            "Foundation.NSRegularExpression.Options",
            "Foundation.NSAttributedString.Key",
            // StoreKit
            "StoreKit.SKPaymentTransactionState", "StoreKit.SKError.Code",
            "StoreKit.SKProduct.PeriodUnit", "StoreKit.SKProductDiscount.PaymentMode",
            // CoreBluetooth
            "CoreBluetooth.CBManagerState", "CoreBluetooth.CBManagerAuthorization",
            "CoreBluetooth.CBPeripheralState", "CoreBluetooth.CBCharacteristicProperties",
            "CoreBluetooth.CBAttributePermissions", "CoreBluetooth.CBCharacteristicWriteType",
            // Matter — MatterSupport's WiFiScanResult.security/.band reference these enums
            // from Apple's pure-ObjC Matter framework. valueTypes-listing keeps them off
            // the Class-bridged path; MatterDatabase.xml supplies the actual TypeRecord
            // (enum for Band/uint8_t, struct for Security/NS_OPTIONS).
            "Matter.MTRNetworkCommissioningWiFiBand",
            "Matter.MTRNetworkCommissioningWiFiSecurity",
            // Photos
            "Photos.PHImageContentMode",
            "Photos.PHAuthorizationStatus", "Photos.PHAccessLevel",
            "Photos.PHAssetMediaType", "Photos.PHAssetMediaSubtype",
            "Photos.PHAssetCollectionType", "Photos.PHAssetCollectionSubtype",
            "Photos.PHAssetResourceType",
            // PhotosUI
            "PhotosUI.PHPickerResult", "PhotosUI.PHPickerFilter",
            // QuartzCore — only the genuine OptionSet/struct value types remain. The
            // NSString-typedef RawRepresentable structs (CAContentsFormat, CACornerCurve, ...)
            // are reclassified as Foundation.NSString-bridged classes.
            "QuartzCore.CATransform3D", "QuartzCore.CACornerMask",
            "QuartzCore.CAEdgeAntialiasingMask", "QuartzCore.CAAutoresizingMask",
            // CoreLocation
            "CoreLocation.CLLocationCoordinate2D", "CoreLocation.CLAuthorizationStatus",
            "CoreLocation.CLAccuracyAuthorization", "CoreLocation.CLLocationDirection",
            "CoreLocation.CLLocationDistance", "CoreLocation.CLLocationDegrees",
            // NaturalLanguage — NLLanguage / NLTagScheme are NSString-typedef structs reclassified
            // as Foundation.NSString-bridged classes; NLTag (string-constant static
            // class) and NLTokenUnit (integer enum) remain off the Class-bridged path.
            "NaturalLanguage.NLTag", "NaturalLanguage.NLTokenUnit",
            // CoreML
            "CoreML.MLComputeUnits", "CoreML.MLFeatureType", "CoreML.MLMultiArrayDataType",
            // Metal
            "Metal.MTLSize", "Metal.MTLOrigin", "Metal.MTLRegion",
            "Metal.MTLClearColor", "Metal.MTLViewport", "Metal.MTLScissorRect",
            "Metal.MTLPixelFormat", "Metal.MTLPrimitiveType",
            "Metal.MTLStorageMode", "Metal.MTLResourceOptions",
            // Network
            "Network.NWEndpoint.Port",
            // PassKit
            "PassKit.PKPaymentButtonType", "PassKit.PKPaymentButtonStyle",
            "PassKit.PKPaymentNetwork", "PassKit.PKPaymentAuthorizationStatus",
            "PassKit.PKPaymentMethodType", "PassKit.PKAddPassButtonStyle",
            "PassKit.PKMerchantCapability", "PassKit.PKShippingType",
            // StoreKit 2 bug #4 flattened these Swift-only format styles into nonexistent Microsoft.iOS type names.
            "Foundation.Date.ComponentsFormatStyle",
            "Foundation.Decimal.FormatStyle.Currency",
            "Foundation.Locale.Currency",
            "CoreMotion.CMAcceleration",
            "CoreMotion.CMRotationRate",
            "CoreMotion.CMQuaternion",
            "CoreMotion.CMMagneticField",
            "CoreMotion.CMCalibratedMagneticField",
            "CoreMotion.CMRotationMatrix",
        };

        Assert.All(expectedValueTypes, vt =>
            Assert.True(AppleFrameworkRegistry.IsKnownValueType(vt),
                $"IsKnownValueType('{vt}') should be true."));
    }

    [Fact]
    public void JsonLoaded_AllTypeNameRemaps_ArePresent()
    {
        // Complete set of type name remaps from the original hardcoded data
        var expectedRemaps = new Dictionary<string, string>
        {
            // Foundation class remaps
            ["Foundation.Bundle"] = "Foundation.NSBundle",
            ["Foundation.NotificationCenter"] = "Foundation.NSNotificationCenter",
            ["Foundation.UserDefaults"] = "Foundation.NSUserDefaults",
            ["Foundation.Timer"] = "Foundation.NSTimer",
            ["Foundation.RunLoop"] = "Foundation.NSRunLoop",
            ["Foundation.Operation"] = "Foundation.NSOperation",
            ["Foundation.OperationQueue"] = "Foundation.NSOperationQueue",
            ["Foundation.BlockOperation"] = "Foundation.NSBlockOperation",
            ["Foundation.ProcessInfo"] = "Foundation.NSProcessInfo",
            ["Foundation.Thread"] = "Foundation.NSThread",
            ["Foundation.FileManager"] = "Foundation.NSFileManager",
            ["Foundation.FileHandle"] = "Foundation.NSFileHandle",
            ["Foundation.UndoManager"] = "Foundation.NSUndoManager",
            ["Foundation.Progress"] = "Foundation.NSProgress",
            ["Foundation.Scanner"] = "Foundation.NSScanner",
            ["Foundation.Formatter"] = "Foundation.NSFormatter",
            ["Foundation.NumberFormatter"] = "Foundation.NSNumberFormatter",
            ["Foundation.DateFormatter"] = "Foundation.NSDateFormatter",
            ["Foundation.InputStream"] = "Foundation.NSInputStream",
            ["Foundation.OutputStream"] = "Foundation.NSOutputStream",
            ["Foundation.Stream"] = "Foundation.NSStream",
            ["Foundation.URLSession"] = "Foundation.NSUrlSession",
            ["Foundation.URLSessionTask"] = "Foundation.NSUrlSessionTask",
            ["Foundation.URLSessionDataTask"] = "Foundation.NSUrlSessionDataTask",
            ["Foundation.URLSessionDownloadTask"] = "Foundation.NSUrlSessionDownloadTask",
            ["Foundation.URLSessionUploadTask"] = "Foundation.NSUrlSessionUploadTask",
            ["Foundation.URLSessionStreamTask"] = "Foundation.NSUrlSessionStreamTask",
            ["Foundation.URLSessionWebSocketTask"] = "Foundation.NSUrlSessionWebSocketTask",
            ["Foundation.URLSessionConfiguration"] = "Foundation.NSUrlSessionConfiguration",
            ["Foundation.URLSessionTaskMetrics"] = "Foundation.NSUrlSessionTaskMetrics",
            ["Foundation.URLSessionTaskTransactionMetrics"] = "Foundation.NSUrlSessionTaskTransactionMetrics",
            ["Foundation.URLResponse"] = "Foundation.NSUrlResponse",
            ["Foundation.HTTPURLResponse"] = "Foundation.NSHttpUrlResponse",
            ["Foundation.CachedURLResponse"] = "Foundation.NSCachedUrlResponse",
            ["Foundation.URLAuthenticationChallenge"] = "Foundation.NSUrlAuthenticationChallenge",
            ["Foundation.URLCredential"] = "Foundation.NSUrlCredential",
            ["Foundation.URLCredentialStorage"] = "Foundation.NSUrlCredentialStorage",
            ["Foundation.URLProtectionSpace"] = "Foundation.NSUrlProtectionSpace",
            ["Foundation.URLCache"] = "Foundation.NSUrlCache",
            ["Foundation.URLProtocol"] = "Foundation.NSUrlProtocol",
            ["Foundation.URLConnection"] = "Foundation.NSUrlConnection",
            ["Foundation.URLSessionWebSocketTask.Message"] = "Foundation.NSUrlSessionWebSocketMessage",
            ["Foundation.HTTPCookie"] = "Foundation.NSHttpCookie",
            ["Foundation.HTTPCookieStorage"] = "Foundation.NSHttpCookieStorage",
            ["Foundation.JSONSerialization"] = "Foundation.NSJsonSerialization",
            ["Foundation.NSURL"] = "Foundation.NSUrl",
            ["Foundation.NSUUID"] = "Foundation.NSUuid",
            ["Foundation._NSRange"] = "Foundation.NSRange",
            ["Foundation.JSONSerialization.ReadingOptions"] = "Foundation.NSJsonReadingOptions",
            ["Foundation.JSONSerialization.WritingOptions"] = "Foundation.NSJsonWritingOptions",
            ["Foundation.URLSessionWebSocketTask.CloseCode"] = "Foundation.NSUrlSessionWebSocketCloseCode",
            ["Foundation.Stream.Event"] = "Foundation.NSStreamEvent",
            ["Foundation.Operation.QueuePriority"] = "Foundation.NSOperationQueuePriority",
            ["Foundation.URLCredential.Persistence"] = "Foundation.NSUrlCredentialPersistence",
            ["Foundation.URLSession.ResponseDisposition"] = "Foundation.NSUrlSessionResponseDisposition",
            ["Foundation.URLSession.AuthChallengeDisposition"] = "Foundation.NSUrlSessionAuthChallengeDisposition",
            ["Foundation.RunLoop.Mode"] = "Foundation.NSString",
            ["Foundation.FileAttributeKey"] = "Foundation.NSString",
            ["Foundation.NSRegularExpression.Options"] = "Foundation.NSRegularExpressionOptions",
            ["Foundation.NSData.WritingOptions"] = "Foundation.NSDataWritingOptions",
            ["Foundation.NSAttributedString.Key"] = "Foundation.NSString",
            // AVFoundation
            ["AVFoundation.AVURLAsset"] = "AVFoundation.AVUrlAsset",
            ["AVFoundation.AVMIDIPlayer"] = "AVFoundation.AVMidiPlayer",
            ["AVFoundation.AVCaptureDevice.FocusMode"] = "AVFoundation.AVCaptureFocusMode",
            // NSString-typedef RawRepresentable structs: remap to Foundation.NSString
            // so they bridge as strings rather than synthesizing non-existent AVFoundation classes.
            // Mirrors the QuartzCore CA* treatment below; AVFoundationDatabase.xml carries the same.
            ["AVFoundation.AVMediaType"] = "Foundation.NSString",
            ["AVFoundation.AVFileType"] = "Foundation.NSString",
            ["AVFoundation.AVLayerVideoGravity"] = "Foundation.NSString",
            ["AVFoundation.AVCaptureDevice.DeviceType"] = "Foundation.NSString",
            // NaturalLanguage NSString-typedef RawRepresentable structs: remap to
            // Foundation.NSString so the no-XML registry path agrees with NaturalLanguageDatabase.xml
            // (which models them as Foundation.NSString-bridged classes) instead of auto-bridging
            // them to a non-existent NaturalLanguage.NLLanguage / NLTagScheme.
            ["NaturalLanguage.NLLanguage"] = "Foundation.NSString",
            ["NaturalLanguage.NLTagScheme"] = "Foundation.NSString",
            // QuartzCore
            ["QuartzCore.CALayerContentsGravity"] = "Foundation.NSString",
            ["QuartzCore.CAMediaTimingFunctionName"] = "Foundation.NSString",
            ["QuartzCore.CATransitionType"] = "Foundation.NSString",
            ["QuartzCore.CATransitionSubtype"] = "Foundation.NSString",
            ["QuartzCore.CAKeyframeAnimation"] = "CoreAnimation.CAKeyFrameAnimation",
            ["QuartzCore.CATransform3D"] = "CoreAnimation.CATransform3D",
            ["QuartzCore.CACornerMask"] = "CoreAnimation.CACornerMask",
            ["QuartzCore.CAEdgeAntialiasingMask"] = "CoreAnimation.CAEdgeAntialiasingMask",
            ["QuartzCore.CAAutoresizingMask"] = "CoreAnimation.CAAutoresizingMask",
            // NSString-typedef RawRepresentable structs: remap to Foundation.NSString
            // so they bridge as strings rather than synthesizing non-existent CoreAnimation enums.
            ["QuartzCore.CAContentsFormat"] = "Foundation.NSString",
            ["QuartzCore.CACornerCurve"] = "Foundation.NSString",
            ["QuartzCore.CAGradientLayerType"] = "Foundation.NSString",
            ["QuartzCore.CATextLayerAlignmentMode"] = "Foundation.NSString",
            ["QuartzCore.CATextLayerTruncationMode"] = "Foundation.NSString",
            ["QuartzCore.CAScroll"] = "Foundation.NSString",
            ["QuartzCore.CADynamicRange"] = "Foundation.NSString",
            ["QuartzCore.CAToneMapMode"] = "Foundation.NSString",
            // UIKit
            ["UIKit.UIImage.RenderingMode"] = "UIKit.UIImageRenderingMode",
            ["UIKit.UIView.AnimationOptions"] = "UIKit.UIViewAnimationOptions",
            ["UIKit.NSUnderlineStyle"] = "Foundation.NSUnderlineStyle",
            ["UIKit.NSLayoutConstraint.Relation"] = "UIKit.NSLayoutRelation",
            ["UIKit.NSParagraphStyle.LineBreakStrategy"] = "UIKit.NSLineBreakStrategy",
            ["UIKit.UIFont.TextStyle"] = "Foundation.NSString",
            ["UIKit.UIView.ContentMode"] = "UIKit.UIViewContentMode",
            ["UIKit.UIBarStyle"] = "UIKit.UIBarStyle",
            ["UIKit.UIKeyboardAppearance"] = "UIKit.UIKeyboardAppearance",
            ["UIKit.UITextField.ViewMode"] = "UIKit.UITextFieldViewMode",
            ["UIKit.UIActivityIndicatorView.Style"] = "UIKit.UIActivityIndicatorViewStyle",
            ["UIKit.UIBlurEffect.Style"] = "UIKit.UIBlurEffectStyle",
            ["UIKit.UITableView.Style"] = "UIKit.UITableViewStyle",
            ["UIKit.UIModalPresentationStyle"] = "UIKit.UIModalPresentationStyle",
            ["UIKit.UIUserInterfaceStyle"] = "UIKit.UIUserInterfaceStyle",
            ["UIKit.UIControl.State"] = "UIKit.UIControlState",
            ["UIKit.UIControl.Event"] = "UIKit.UIControlEvent",
            ["UIKit.UIAccessibilityCustomRotor.Direction"] = "UIKit.UIAccessibilityCustomRotorDirection",
            // Photos
            ["Photos.PHImageContentMode"] = "Photos.PHImageContentMode",
            // ARKit
            ["ARKit.ARRaycastQuery.Target"] = "ARKit.ARRaycastTarget",
            ["ARKit.ARRaycastQuery.TargetAlignment"] = "ARKit.ARRaycastTargetAlignment",
            ["ARKit.ARHitTestResult.ResultType"] = "ARKit.ARHitTestResultType",
        };

        Assert.All(expectedRemaps, entry =>
        {
            var (swiftName, expectedNetName) = entry;
            Assert.True(AppleFrameworkRegistry.TryGetNetTypeName(swiftName, out var netName),
                $"Type remap for '{swiftName}' should be present");
            Assert.Equal(expectedNetName, netName);
        });
    }

    [Fact]
    public void JsonLoaded_AllObjCPrefixes_AreDetected()
    {
        // All ObjC prefixes from the original hardcoded set, tested via HasObjCClassPrefix
        var prefixTests = new[]
        {
            ("Module.UIView", true),      // UI
            ("Module.NSObject", true),     // NS
            ("Module.MKMapView", true),    // MK
            ("Module.CLLocation", true),   // CL
            ("Module.CBManager", true),    // CB
            ("Module.CKRecord", true),     // CK
            ("Module.CNContact", true),    // CN
            ("Module.EKEvent", true),      // EK
            ("Module.GKSession", true),    // GK
            ("Module.HKStore", true),      // HK
            ("Module.HMHome", true),       // HM
            ("Module.MFMailer", true),     // MF
            ("Module.MCSession", true),    // MC
            ("Module.MPPlayer", true),     // MP
            ("Module.MTLDevice", true),    // MT (not MTK — MT matches first)
            ("Module.MTKView", true),      // MTK
            ("Module.PKPass", true),       // PK
            ("Module.SCNNode", true),      // SC
            ("Module.SKProduct", true),    // SK
            ("Module.WKWebView", true),    // WK
            ("Module.VNRequest", true),    // VN
            ("Module.ARSession", true),    // AR
            ("Module.ASAuth", true),       // AS
            ("Module.LAContext", true),    // LA
            ("Module.NEProvider", true),   // NE
            ("Module.UNNotification", true), // UN
            ("Module.INIntent", true),     // IN
            ("Module.CALayer", true),      // CA
            ("Module.CIFilter", true),     // CI
            ("Module.SFSafari", true),     // SF
            ("Module.SLRequest", true),    // SL
            ("Module.CPTemplate", true),   // CP
            ("Module.FPManager", true),    // FP
            ("Module.REEntity", true),     // RE
            ("Module.AVPlayer", true),     // AV
            ("Module.PHAsset", true),      // PH
            ("Module.NWEndpoint", true),   // NW
            ("Module.MLModel", true),      // ML
            ("Module.GCController", true), // GC
            ("Module.NLTagger", true),     // NL
            ("Module.SNRequest", true),    // SN
            ("Module.MTRSetupPayload", true), // MTR (Matter framework)
            // CoreNFC's prefix corrected from the bogus "NK" to "NFC", and the
            // previously-missing CM / CS / CT / PDF / WC class prefixes were registered.
            ("Module.NFCNDEFMessage", true), // NFC (was incorrectly "NK")
            ("Module.CMSampleBuffer", true), // CM (CoreMedia / CoreMotion)
            ("Module.CSSearchableItem", true), // CS (CoreSpotlight)
            ("Module.CTCarrier", true),    // CT (CoreTelephony)
            ("Module.PDFDocument", true),  // PDF (PDFKit)
            ("Module.WCSession", true),    // WC (WatchConnectivity)
            ("UIKit.UIImage", true),
            ("Foundation.NSString", true),
            ("CoreMotion.CMMotionManager", true),
            ("Foundation.Bundle", false),
            ("Foundation.Timer", false),
            ("Foundation.Data", false),
            ("StoreKit.Product", false),
            ("CoreLocation.Coordinate", false),
            ("MyModule.MyClass", false),
            ("NoModule", false),
            ("", false),
            ("Foundation.N", false),
            ("Foundation.NS", false),
        };

        Assert.All(prefixTests, entry =>
        {
            var (name, expected) = entry;
            Assert.True(AppleFrameworkRegistry.HasObjCClassPrefix(name) == expected,
                $"HasObjCClassPrefix('{name}') should be {expected}.");
        });
    }

    [Fact]
    public void JsonLoaded_AllPlatformUnavailableModules_ArePresent()
    {
        // Derive the (module, platform) exclusions from the JSON itself so this test stays
        // exhaustive by construction — every platformUnavailable annotation must be honored by
        // IsModuleAvailableOnPlatform. A hand-maintained list silently drifted before (WebKit/tvOS
        // was added to the JSON but never to the test).
        var annotations = ReadPlatformUnavailableAnnotations();
        Assert.NotEmpty(annotations);

        // WebKit/tvOS is the annotation the old hardcoded list missed — assert it explicitly so a
        // regression that drops it from the JSON is a named failure, not a silent count change.
        Assert.Contains(("WebKit", "tvOS"), annotations);

        foreach (var (module, platformString) in annotations)
        {
            // Fail closed on any platform string the loader does not map. AppleFrameworkRegistry's
            // platformUnavailable loader recognizes "tvOS"/"macOS"/"MacCatalyst"; a new platform
            // annotation would otherwise be silently dropped (the module would read as AVAILABLE
            // everywhere). Forcing the mapping here means loader support must land before the
            // annotation does.
            var platform = platformString switch
            {
                "tvOS" => ApplePlatform.tvOS,
                "macOS" => ApplePlatform.macOS,
                "MacCatalyst" => ApplePlatform.MacCatalyst,
                _ => throw new Xunit.Sdk.XunitException(
                    $"platformUnavailable annotation '{module}' → '{platformString}' uses a platform " +
                    $"string the AppleFrameworkRegistry loader does not map (only tvOS/macOS/MacCatalyst " +
                    $"are recognized). Add loader support before annotating this platform."),
            };

            Assert.False(
                AppleFrameworkRegistry.IsModuleAvailableOnPlatform(module, platform),
                $"'{module}' is annotated platformUnavailable on {platformString} but " +
                $"IsModuleAvailableOnPlatform reports it AVAILABLE.");
        }
    }

    [Fact]
    public void JsonLoaded_NoFalsePositives_AutoBridge()
    {
        // Modules that must NOT be in auto-bridge
        var notAutoBridge = new[]
        {
            "CoreAnimation", "CoreMedia", "CoreMotion", "Metal", "MetalKit",
            "GameKit", "LocalAuthentication", "CoreNFC", "CarPlay",
            "ClassKit", "CoreTelephony", "FileProvider", "MessageUI", "Social",
            "WatchConnectivity", "MediaPlayer", "GameController", "Network",
        };

        foreach (var module in notAutoBridge)
        {
            Assert.False(AppleFrameworkRegistry.IsAutoBridgeModule(module),
                $"'{module}' should NOT be in AutoBridge");
        }
    }

    [Fact]
    public void JsonLoaded_NoFalsePositives_Unsupported()
    {
        // Regular frameworks must not be unsupported
        var notUnsupported = new[]
        {
            "Foundation", "UIKit", "AVFoundation", "CoreData", "Photos",
        };

        foreach (var module in notUnsupported)
        {
            Assert.False(AppleFrameworkRegistry.IsUnsupportedModule(module),
                $"'{module}' should NOT be unsupported");
        }
    }

    // --- CoreGraphics / Apple Framework Type Edge Cases ---

    [Fact]
    public void CoreGraphics_IsNotAutoBridgeModule()
    {
        // CoreGraphics types are handled via XML database, not auto-bridge.
        // Auto-bridge is for ObjC-class-heavy frameworks; CG is pure C/value types.
        Assert.False(AppleFrameworkRegistry.IsAutoBridgeModule("CoreGraphics"));
    }

    [Fact]
    public void CoreGraphicsTypes_ValueTypeClassification()
    {
        (string name, bool expected)[] cases =
        [
            ("CoreGraphics.CGPoint", false),  // CG types are value types, but not in registry's known set
            ("CoreGraphics.CGSize", false),
            ("CoreGraphics.CGRect", false),
            ("CoreFoundation.CGFloat", false),  // CGFloat is a primitive alias, not a struct
        ];

        Assert.All(cases, entry =>
        {
            var (name, expected) = entry;
            // CoreGraphics types are NOT in the registry's IsKnownValueType set because
            // they're handled via CoreGraphicsDatabase.xml at the TypeDatabase level.
            // This test documents that the registry defers to XML for CG type classification.
            Assert.Equal(expected, AppleFrameworkRegistry.IsKnownValueType(name));
        });
    }

    // --- ShouldSuppressDeclaredWrapperImport ---
    //
    // Broad gate. True for every Apple framework registered in apple-frameworks.json
    // (autoBridge, optionalFallback, concreteClassFallback, unsupported, plus
    // wrapperImportable surface-coverage entries) AND the Swift stdlib / ObjC runtime
    // modules that never appear in the JSON. The wrapper Swift source skips re-emitting
    // declared `import X` lines for these because the umbrella chain (or
    // surface-driven imports) already cover them.

    [Fact]
    public void WrapperImportSuppressionAndSystemReexportFollowSeparatePolicies()
    {
        // RealityFoundation is suppressed in wrappers, yet nested declarations flow through
        // the parser's cross-module extension path instead of inheriting system ownership.
        (string Module, bool SuppressImport, bool AllowSystemReexport)[] expected =
        [
            ("Swift", true, true),
            ("Foundation", true, true),
            ("UIKit", true, true),
            ("Security", true, true),
            ("_Concurrency", true, true),
            ("ObjectiveC", true, true),
            ("Dispatch", true, true),
            ("CoreFoundation", true, true),
            ("CoreGraphics", false, false),
            ("SwiftUI", true, true),
            ("SwiftUICore", true, true),
            ("RealityFoundation", true, false),
            ("FixturePayments", false, false),
            ("NetClient", false, false),
            ("MyCustomLib", false, false),
            ("", false, false),
            ("SceneKit", true, true),
        ];

        var rows = expected.SelectMany(entry => new[]
        {
            (entry.Module, Predicate: nameof(AppleFrameworkRegistry.ShouldSuppressDeclaredWrapperImport),
                Expected: entry.SuppressImport, Actual: AppleFrameworkRegistry.ShouldSuppressDeclaredWrapperImport(entry.Module)),
            (entry.Module, Predicate: nameof(AppleFrameworkRegistry.IsSystemReexportAllowedModule),
                Expected: entry.AllowSystemReexport, Actual: AppleFrameworkRegistry.IsSystemReexportAllowedModule(entry.Module)),
        });
        Assert.All(rows, row => Assert.True(row.Actual == row.Expected,
            $"{row.Predicate}('{row.Module}') should be {row.Expected}."));
    }

    // --- IsObjCBridgedTypeName ---
    //
    // Per-module ObjC prefix gate. Modules that declare an `objcPrefixes` entry in
    // apple-frameworks.json get a strict per-module check (Swift-only types whose
    // names don't match return false); modules without a declared prefix list
    // preserve the conservative "all autoBridge class types are ObjC" behavior.

    [Fact]
    public void IsObjCBridgedTypeName_ReturnsExpected()
    {
        (string module, string moduleQualifiedName, bool expected)[] cases =
        [
            // RealityKit declares ["RE"]: Swift-only protocols/classes whose names don't
            // start with RE must NOT be classified as ObjC. SynchronizationPeerID
            // was wrongly filtered out of effective protocols before this fix.
            ("RealityKit", "RealityKit.SynchronizationPeerID", false),
            ("RealityKit", "RealityKit.MultipeerConnectivityService", false),
            ("RealityKit", "RealityKit.Entity", false),
            ("RealityKit", "RealityKit.REEntity", true),   // hypothetical RE-prefixed name still classifies as ObjC
            // MultipeerConnectivity declares ["MC"]: MCSession is real ObjC; SessionState is Swift-only.
            ("MultipeerConnectivity", "MultipeerConnectivity.MCSession", true),
            ("MultipeerConnectivity", "MultipeerConnectivity.SessionState", false),
            // UIKit declares ["UI"]: UIView passes; a Swift-only protocol like
            // UICoordinateSpace is still UI-prefixed and stays ObjC. Genuinely Swift-only
            // names (no UI prefix) get correctly re-classified.
            ("UIKit", "UIKit.UIView", true),
            ("UIKit", "UIKit.UICoordinateSpace", true),
            ("UIKit", "UIKit.MyHypotheticalSwiftType", false),
            // AVFoundation declares ["AV"]: AVPlayer is ObjC; a Swift-only protocol with no
            // AV prefix correctly returns false.
            ("AVFoundation", "AVFoundation.AVPlayer", true),
            ("AVFoundation", "AVFoundation.SomeSwiftProtocol", false),
            // ARKit declares ["AR"]: ARSession is ObjC; valueTypes-listed entries stay false.
            ("ARKit", "ARKit.ARSession", true),
            ("ARKit", "ARKit.ARRaycastQuery.Target", false),   // listed in valueTypes
            // Matter declares ["MTR"]: MTRSetupPayload is genuine ObjC; the two WiFi value
            // types are excluded so MatterDatabase.xml supplies their TypeRecords instead
            // of synthesizing bogus Class records.
            ("Matter", "Matter.MTRSetupPayload", true),
            ("Matter", "Matter.MTRNetworkCommissioningWiFiBand", false),
            ("Matter", "Matter.MTRNetworkCommissioningWiFiSecurity", false),
            // Foundation declares ["NS"]: NSString is ObjC; non-NS Foundation types
            // (Bundle, Timer, etc. — handled separately by TryGetNetTypeName).
            ("Foundation", "Foundation.NSString", true),
            ("Foundation", "Foundation.LocalizedError", false),
            // AppKit declares no prefix list — preserves the "all autoBridge class types
            // are ObjC" backstop so existing AppKit consumers don't regress while the
            // prefix list waits to be backfilled.
            ("AppKit", "AppKit.NSWindow", true),
            ("AppKit", "AppKit.SomeSwiftType", true),
            // CoreSpotlight / PDFKit declare a strict per-module prefix gate now: a
            // prefix-matching class bridges, a non-matching Swift sibling does not.
            ("CoreSpotlight", "CoreSpotlight.CSSearchableItem", true),
            ("CoreSpotlight", "CoreSpotlight.SomeSwiftType", false),
            ("PDFKit", "PDFKit.PDFDocument", true),
            ("PDFKit", "PDFKit.SomeSwiftType", false),
            // _LocationEssentials: CLLocationCoordinate2D is BOTH a value type and a remap.
            // The value-type exclusion runs before the typeRemap gate, so the coordinate struct is NOT
            // force-classified as an ObjC class, while its sibling CLLocation (remap-only) still bridges.
            ("_LocationEssentials", "_LocationEssentials.CLLocationCoordinate2D", false),
            ("_LocationEssentials", "_LocationEssentials.CLLocation", true),
            // Non-autoBridge module — never classified as ObjC.
            ("RealityFoundation", "RealityFoundation.SynchronizationPeerID", false),
            ("MyCustomLib", "MyCustomLib.MyType", false),
            ("", "", false),
        ];

        Assert.All(cases, entry =>
        {
            var (module, moduleQualifiedName, expected) = entry;
            Assert.Equal(expected, AppleFrameworkRegistry.IsObjCBridgedTypeName(module, moduleQualifiedName));
        });
    }

    // --- TryGetPackageId ---
    // Cross-framework dep-edge auto-injection lives or dies on this lookup. Modules with
    // a registered packageId resolve to a SwiftBindings.Apple.<Module> NuGet ID; modules
    // without one (markers like Swift / _Concurrency, or Apple SDK modules that don't ship
    // as a standalone binding package) MUST return false so the MSBuild target skips them.

    [Fact]
    public void TryGetPackageId_ReturnsRegisteredPackageId()
    {
        (string module, string expectedPackageId)[] cases =
        [
            ("RealityKit", "SwiftBindings.Apple.RealityKit"),
            ("RealityFoundation", "SwiftBindings.Apple.RealityFoundation"),
            ("Matter", "SwiftBindings.Apple.Matter"),
        ];

        Assert.All(cases, entry =>
        {
            var (module, expectedPackageId) = entry;
            Assert.True(AppleFrameworkRegistry.TryGetPackageId(module, out var packageId));
            Assert.Equal(expectedPackageId, packageId);
        });
    }

    // --- IsWrapperImportableModule ---
    // Source of truth for "should the generated wrapper Swift emit `import X`?" — the
    // predicate that ModuleHandler.CollectFrameworkImports / CheckTypeNameForFrameworkImport
    // route through. Pinned positive cases cover representative buckets (UI framework,
    // newer SDK framework, ObjC sibling that triggered the MatterSupport gap, system
    // C-bridge module). Pinned negative cases cover the intentional exclusions:
    // unconditional imports (Foundation), ambient collision (Network), umbrella-source
    // modules whose wrapper import is rewritten via compileImportModule
    // (RealityFoundation → RealityKit), SPI modules (_LocationEssentials), and Swift
    // markers (_Concurrency, Dispatch, ObjectiveC).

    [Fact]
    public void IsWrapperImportableModule_ReturnsTrueForImportableModules()
    {
        string[] cases =
        [
            "UIKit",
            "AppKit",
            "CoreGraphics",
            "Matter",
            "RealityKit",
            "WeatherKit",
            "OSLog",
            "AppIntents",
            "CoreSpotlight",
        ];

        Assert.All(cases, module =>
        {
            Assert.True(AppleFrameworkRegistry.IsWrapperImportableModule(module));
        });
    }

    [Fact]
    public void IsWrapperImportableModule_ReturnsFalseForExcludedOrUnknownModules()
    {
        string[] cases =
        [
            "Foundation",
            "Network",
            "RealityFoundation",
            "_LocationEssentials",
            "_Concurrency",
            "Dispatch",
            "ObjectiveC",
            "MyCustomLib",
            "",
        ];

        Assert.All(cases, module =>
        {
            Assert.False(AppleFrameworkRegistry.IsWrapperImportableModule(module));
        });
    }

    [Fact]
    public void TryGetPackageId_ReturnsFalseForUnregisteredModules()
    {
        string[] cases =
        [
            // Marker imports — never have a packageId
            "Swift",
            "_Concurrency",
            "_StringProcessing",
            "simd",
            "__ObjC",
            "Builtin",
            // Apple SDK modules in the registry but without a standalone binding package
            "Foundation",
            "UIKit",
            "ARKit",
            "Combine",
            // Unknown / non-Apple modules
            "MyCustomLib",
            "",
        ];

        Assert.All(cases, module =>
        {
            Assert.False(AppleFrameworkRegistry.TryGetPackageId(module, out var packageId));
            Assert.True(string.IsNullOrEmpty(packageId));
        });
    }

    // ──────────────────────────────────────────────
    // Finding 24: ObjC type-mapping tables folded into the registry
    //
    // The five ObjC lookup tables that used to live inline in ObjCTypeMapper
    // (pointer types, CoreFoundation Ref types, primitive types, acronym
    // conventions, value types) plus StructsAndEnumsEmitter's SystemStructs set
    // now load from the embedded objc-type-mappings.json under a schema-version
    // handshake. These tests pin that the fold loaded (not silently empty) and
    // that representative entries from each table resolve through the registry.
    // ──────────────────────────────────────────────

    [Fact]
    public void HasObjCTypeMappings_IsTrue_EveryTableLoaded()
    {
        // The embedded objc-type-mappings.json must load every table non-empty.
        // ObjCTypeMapper's static constructor startup-asserts on exactly this — a
        // false here means the resource failed to embed or the schema version
        // mismatched, which would otherwise silently pass every ObjC type through
        // as a bare name.
        Assert.True(AppleFrameworkRegistry.HasObjCTypeMappings);
    }

    [Fact]
    public void TryMapObjCPointerType_FoldedEntries_Resolve()
    {
        (string objc, string expected)[] cases =
        [
            ("NSString", "string"),
            ("NSURL", "NSUrl"),
            ("NSObject", "NSObject"),
        ];

        Assert.All(cases, entry =>
        {
            var (objc, expected) = entry;
            Assert.True(AppleFrameworkRegistry.TryMapObjCPointerType(objc, out var mapped));
            Assert.Equal(expected, mapped);
            Assert.True(AppleFrameworkRegistry.IsObjCPointerType(objc));
        });
    }

    [Fact]
    public void TryMapCoreFoundationRefType_FoldedEntries_Resolve()
    {
        (string objc, string expected)[] cases =
        [
            ("CGImageRef", "CGImage"),
            ("CGColorRef", "CGColor"),
            ("CGColorSpaceRef", "CGColorSpace"),
        ];

        Assert.All(cases, entry =>
        {
            var (objc, expected) = entry;
            Assert.True(AppleFrameworkRegistry.TryMapCoreFoundationRefType(objc, out var mapped));
            Assert.Equal(expected, mapped);
            Assert.True(AppleFrameworkRegistry.IsCoreFoundationRefType(objc));
        });
    }

    [Fact]
    public void TryMapObjCPrimitiveType_FoldedEntries_Resolve()
    {
        (string objc, string expected)[] cases =
        [
            ("BOOL", "bool"),
            ("NSInteger", "nint"),
            ("CGFloat", "nfloat"),
        ];

        Assert.All(cases, entry =>
        {
            var (objc, expected) = entry;
            Assert.True(AppleFrameworkRegistry.TryMapObjCPrimitiveType(objc, out var mapped));
            Assert.Equal(expected, mapped);
            Assert.True(AppleFrameworkRegistry.IsObjCPrimitiveType(objc));
        });
    }

    [Fact]
    public void IsObjCValueType_FoldedEntries_Recognized()
    {
        string[] cases =
        [
            "CGRect",
            "CGPoint",
            "CGSize",
        ];

        Assert.All(cases, name =>
        {
            Assert.True(AppleFrameworkRegistry.IsObjCValueType(name));
        });
    }

    [Fact]
    public void IsObjCSystemStruct_FoldedEntries_Recognized()
    {
        // SystemStructs was the sixth table (formerly inline in StructsAndEnumsEmitter):
        // structs MAUI's framework bindings already define and we must not re-emit.
        // At least one well-known entry must be recognized; the precise set is data.
        Assert.True(AppleFrameworkRegistry.IsObjCSystemStruct("CGRect"));
    }

    [Fact]
    public void ObjCAcronymConventions_FoldedTable_OrderedLongerFirst()
    {
        var conventions = AppleFrameworkRegistry.ObjCAcronymConventions;
        Assert.NotEmpty(conventions);
        // The table must be ordered longer-ObjC-token-first so substring replacement
        // does not corrupt overlapping acronyms (e.g. HTTPS before HTTP). Verify the
        // ObjC keys are sorted by descending length.
        for (var i = 1; i < conventions.Count; i++)
            Assert.True(conventions[i - 1].ObjC.Length >= conventions[i].ObjC.Length,
                $"Acronym conventions must be ordered longer-first; '{conventions[i - 1].ObjC}' precedes longer '{conventions[i].ObjC}'");
        // HTTPS must precede HTTP if both present (the canonical overlap).
        var https = conventions.ToList().FindIndex(c => c.ObjC == "HTTPS");
        var http = conventions.ToList().FindIndex(c => c.ObjC == "HTTP");
        if (https >= 0 && http >= 0)
            Assert.True(https < http, "HTTPS must precede HTTP for correct substring replacement");
    }

    // --- IsCGFloat ---

    [Theory]
    [InlineData("CoreGraphics.CGFloat")]
    [InlineData("CoreFoundation.CGFloat")]
    public void IsCGFloat_BothModuleQualifiedSpellings_Recognized(string moduleQualifiedName)
    {
        // CGFloat is declared in CoreGraphics and re-exported through CoreFoundation, so the ABI
        // JSON surfaces both spellings for the same scalar. IsCGFloat is the SSOT the
        // ModuleProcessor float-field detection and scalar-classification special-cases route
        // through instead of re-listing both literals.
        Assert.True(AppleFrameworkRegistry.IsCGFloat(moduleQualifiedName));
    }

    [Fact]
    public void IsCGFloat_NonCGFloatNames_Rejected()
    {
        string[] cases =
        [
            "CGFloat",               // bare (no module) — not a module-qualified spelling
            "Swift.Double",          // a different 8-byte float scalar
            "CoreGraphics.CGPoint",  // a CG struct, not the scalar
            "Foundation.NSNumber",
            "",
        ];

        Assert.All(cases, name =>
        {
            Assert.False(AppleFrameworkRegistry.IsCGFloat(name));
        });
    }

    // --- systemEnums: Apple SDK enums Microsoft.iOS already declares ---

    [Fact]
    public void SystemEnums_KnownEntries_ExposeBothHalves()
    {
        (string objcName, string expectedNamespace, string expectedManagedName)[] cases =
        [
            ("CLAuthorizationStatus", "CoreLocation", "CLAuthorizationStatus"),
            ("CLAccuracyAuthorization", "CoreLocation", "CLAccuracyAuthorization"),
            ("NSFormattingUnitStyle", "Foundation", "NSFormattingUnitStyle"),
            ("NSJSONReadingOptions", "Foundation", "NSJsonReadingOptions"),
            ("UIUserInterfaceStyle", "UIKit", "UIUserInterfaceStyle"),
            ("CGBlendMode", "CoreGraphics", "CGBlendMode"),
        ];

        Assert.All(cases, entry =>
        {
            var (objcName, expectedNamespace, expectedManagedName) = entry;
            // Both halves are consumed by different emitters — the namespace becomes a `using`, the name
            // is what a member's signature binds to — so both are asserted from the ObjC key.
            Assert.True(AppleFrameworkRegistry.IsObjCSystemEnum(objcName));
            Assert.True(AppleFrameworkRegistry.TryMapObjCSystemEnum(objcName, out var managedName));
            Assert.Equal(expectedManagedName, managedName);
            Assert.True(AppleFrameworkRegistry.TryGetObjCSystemEnumNamespace(objcName, out var namespaceName));
            Assert.Equal(expectedNamespace, namespaceName);
        });
    }

    [Fact]
    public void SystemEnums_UnregisteredNames_AreRejected()
    {
        string[] cases =
        [
            "ZZVendorAuthorizationStatus",
            "CLAuthorizationStatusExtra",
            "",
        ];

        Assert.All(cases, objcName =>
        {
            // The table is a vocabulary, not a prefix heuristic: an unregistered name must not resolve,
            // or a third-party enum would bind to a platform type that does not exist.
            Assert.False(AppleFrameworkRegistry.IsObjCSystemEnum(objcName));
            Assert.False(AppleFrameworkRegistry.TryMapObjCSystemEnum(objcName, out _));
            Assert.False(AppleFrameworkRegistry.TryGetObjCSystemEnumNamespace(objcName, out _));
        });
    }

    [Fact]
    public void SystemEnums_EveryEntry_IsSimpleNameOverARegisteredModule()
    {
        // The name half is emitted bare into a member signature and resolved through the `using`, so
        // it must never carry the namespace. The namespace half becomes that emitted `using`, which
        // the platform-availability filter gates by module name — an unregistered module silently
        // bypasses that gate (unknown modules are treated as available), which is the exact cross-TFM
        // CS0246 the filter exists to prevent.
        foreach (var managedName in AppleFrameworkRegistry.ObjCSystemEnumMappedValues)
            Assert.DoesNotContain('.', managedName);

        var unregistered = new List<string>();
        foreach (var objcName in AppleFrameworkRegistry.ObjCSystemEnumNames)
        {
            Assert.True(AppleFrameworkRegistry.TryGetObjCSystemEnumNamespace(objcName, out var ns));
            if (!AppleFrameworkRegistry.IsKnownModule(ns))
                unregistered.Add($"{objcName} -> {ns}");
        }

        Assert.Empty(unregistered);
    }
}
