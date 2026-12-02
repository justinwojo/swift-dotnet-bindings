// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using Xunit;

namespace BindingsGeneration.Tests;

public class TypeDatabaseExtensionsTests : IDisposable
{
    private static readonly Lazy<ManagedReferenceContext> s_iosReferences =
        new(() => ManagedReferenceContext.Resolve(PlatformInfoFactory.Create(ApplePlatform.iOS)));
    private static readonly ConcurrentDictionary<string, Lazy<Task<TypeDatabase>>> s_readOnlyDatabases = new();
    private readonly IDisposable _referenceScope = AppleTypeSurfaceIndex.UseReferenceContext(s_iosReferences.Value);

    public void Dispose() => _referenceScope.Dispose();

    private static readonly string s_dbDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Swift");

    private static Task<TypeDatabase> GetReadOnlyDbAsync(params string[] xmlFileNames) =>
        s_readOnlyDatabases.GetOrAdd(string.Join("|", xmlFileNames),
            _ => new Lazy<Task<TypeDatabase>>(() => LoadDbAsync(xmlFileNames))).Value;

    private static async Task<TypeDatabase> LoadDbAsync(string[] xmlFileNames)
    {
        var typeDatabase = new TypeDatabase();
        foreach (var fileName in xmlFileNames)
            await typeDatabase.LoadModuleDatabaseFromFile(Path.Combine(s_dbDir, fileName));
        return typeDatabase;
    }

    [Fact]
    public void TryGetAnyTypeFallbackInfo_MissingType_ReturnsFallbackInfo()
    {
        var typeDatabase = new TypeDatabase();
        var module = new ModuleTypeDatabase("KnownModule", "/tmp/KnownModule.dylib");
        typeDatabase.AddModuleDatabase(module);

        var found = typeDatabase.TryGetAnyTypeFallbackInfo(new NamedTypeSpec("UnknownModule.MissingType"), out var fallbackInfo);

        Assert.True(found);
        Assert.NotNull(fallbackInfo);
        Assert.Equal("Type is missing from the type database", fallbackInfo.Value.Reason);
        Assert.Equal("UnknownModule.MissingType", fallbackInfo.Value.SwiftType);
    }

    [Fact]
    public void TryGetAnyTypeFallbackInfo_GenericParameter_ReturnsFalse()
    {
        var typeDatabase = new TypeDatabase();

        var found = typeDatabase.TryGetAnyTypeFallbackInfo(new NamedTypeSpec("T"), out var fallbackInfo);

        Assert.False(found);
        Assert.Null(fallbackInfo);
    }

    [Fact]
    public void TryGetAnyTypeFallbackInfo_ExistentialNamedType_ReturnsFallbackInfo()
    {
        var typeDatabase = new TypeDatabase();
        var existential = new NamedTypeSpec("Swift.Encoder")
        {
            IsAny = true
        };

        var found = typeDatabase.TryGetAnyTypeFallbackInfo(existential, out var fallbackInfo);

        Assert.True(found);
        Assert.NotNull(fallbackInfo);
        Assert.Equal("Existential type fallback", fallbackInfo.Value.Reason);
        Assert.Equal("any Swift.Encoder", fallbackInfo.Value.SwiftType);
    }

    [Fact]
    public void DynamicSelf_ResolvesWithoutReportingDegradation()
    {
        // Dynamic Self is not an existential and must not produce an existential fallback report.
        var db = new TypeDatabase();
        var spec = new NamedTypeSpec("Self");

        AssertResolved(db, spec, TypeDatabaseExtensions.AnyType);
    }

    [Theory]
    [InlineData("Swift.OpaquePointer")]
    [InlineData("Swift.UnsafePointer")]
    [InlineData("Swift.UnsafeMutablePointer")]
    [InlineData("Swift.UnsafeRawPointer")]
    [InlineData("Swift.UnsafeMutableRawPointer")]
    [InlineData("Builtin.RawPointer")]
    public void PointerTypes_ResolveToFrozenIntPtr(string swiftType)
    {
        var db = new TypeDatabase();
        var spec = new NamedTypeSpec(swiftType);

        var record = db.GetTypeRecordOrAnyType(spec);
        Assert.Equal(TypeDatabaseExtensions.IntPtrType, record);
        Assert.Equal("System.IntPtr", record.CSharpTypeName.FullyQualifiedName);
        Assert.Equal(TypeRecordFlags.Frozen, record.Flags);
        Assert.Equal(TypeRecordKind.Struct, record.Kind);
        AssertResolved(db, spec, record);
    }

    [Theory]
    [InlineData("ObjectiveC.NSObject")]
    [InlineData("Foundation.NSObject")]
    public void NSObject_ResolvesAsManagedObjCClass(string swiftType)
    {
        var db = new TypeDatabase();
        var spec = new NamedTypeSpec(swiftType);
        var record = db.GetTypeRecordOrAnyType(spec);

        AssertBridgedClass(record, "Foundation.NSObject");
        AssertResolved(db, spec, record);
    }

    private static void AssertBridgedClass(TypeRecord record, string expectedName)
    {
        Assert.Equal(expectedName, record.CSharpTypeName.FullyQualifiedName);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.RequiresMemoryManagement));
        Assert.Equal(TypeRecordKind.Class, record.Kind);
    }

    private static void AssertResolved(TypeDatabase db, NamedTypeSpec spec, TypeRecord expected)
    {
        Assert.Equal(expected, db.GetTypeRecordOrAnyType(spec));
        Assert.Equal(expected, db.GetTypeRecordOrThrow(spec));
        Assert.True(db.TryGetTypeRecord(spec, out var actual), spec.ToString());
        Assert.Equal(expected, actual);
        Assert.True(db.IsTypeProcessed(spec), spec.ToString());
        Assert.False(db.TryGetAnyTypeFallbackInfo(spec, out var fallback), spec.ToString());
        Assert.Null(fallback);
    }

    // --- Non-class ObjectiveC module types are NOT auto-bridged ---

    [Fact]
    public void GetTypeRecordOrAnyType_ObjCSelector_ReturnsAnyType()
    {
        var typeDatabase = new TypeDatabase();

        // ObjectiveC.Selector is a struct, not an NSObject subclass.
        // TypeSpecParser remaps it to Foundation.Selector.
        var record = typeDatabase.GetTypeRecordOrAnyType(new NamedTypeSpec("Foundation.Selector"));

        Assert.Equal(TypeDatabaseExtensions.AnyType, record);
    }

    // --- ObjectiveC module types resolved via FoundationDatabase ---

    [Fact]
    public async Task TryGetTypeRecord_SelectorFromFoundationDb_ReturnsNint()
    {
        // TypeSpecParser rewrites ObjectiveC.Selector → Foundation.Selector.
        // FoundationDatabase.xml contains Selector mapped to nint.
        var db = await GetReadOnlyDbAsync("FoundationDatabase.xml");

        var found = db.TryGetTypeRecord(
            SwiftTypeName.FromModuleQualifiedName("Foundation.Selector"), out var record);

        Assert.True(found, "Foundation.Selector should be found after loading FoundationDatabase");
        Assert.Equal("nint", record!.CSharpTypeName.ToString());
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.Frozen));
        Assert.False(record.Flags.HasFlag(TypeRecordFlags.RequiresMemoryManagement));
    }

    [Fact]
    public async Task TryGetTypeRecord_ObjCBoolFromFoundationDb_ReturnsOneByteBool()
    {
        // ObjCBool is one byte on every Apple target Swift imports it for; an eight-byte carrier
        // read seven bytes past a result and passed garbage in the upper bits of a parameter.
        var db = await GetReadOnlyDbAsync("FoundationDatabase.xml");

        var found = db.TryGetTypeRecord(
            SwiftTypeName.FromModuleQualifiedName("Foundation.ObjCBool"), out var record);

        Assert.True(found, "Foundation.ObjCBool should be found after loading FoundationDatabase");
        Assert.Equal("bool", record!.CSharpTypeName.FullyQualifiedName);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.Frozen));
    }

    [Fact]
    public void AppleFrameworkClasses_ResolveToManagedNames()
    {
        var db = new TypeDatabase();
        (string Swift, string Namespace, string Name)[] expected =
        [
            ("UIKit.UIImage", "UIKit", "UIImage"),
            ("UIKit.UIViewController", "UIKit", "UIViewController"),
            ("UIKit.UIView", "UIKit", "UIView"),
            ("AppKit.NSImage", "AppKit", "NSImage"),
            ("AppKit.NSViewController", "AppKit", "NSViewController"),
            ("CoreImage.CIImage", "CoreImage", "CIImage"),
            ("AVFoundation.AVPlayer", "AVFoundation", "AVPlayer"),
            ("WebKit.WKWebView", "WebKit", "WKWebView"),
            ("PassKit.PKPayment", "PassKit", "PKPayment"),
            ("PassKit.PKShippingMethod", "PassKit", "PKShippingMethod"),
            ("PassKit.PKPaymentRequestShippingMethodUpdate", "PassKit", "PKPaymentRequestShippingMethodUpdate"),
            ("PassKit.PKPaymentRequestCouponCodeUpdate", "PassKit", "PKPaymentRequestCouponCodeUpdate"),
            ("PassKit.PKPaymentAuthorizationResult", "PassKit", "PKPaymentAuthorizationResult"),
            ("QuartzCore.CALayer", "CoreAnimation", "CALayer"),
            ("AVFAudio.AVAudioSession", "AVFoundation", "AVAudioSession"),
            ("Foundation.NSData", "Foundation", "NSData"),
        ];

        Assert.All(expected, entry => AssertBridgedClass(
            db.GetTypeRecordOrAnyType(new NamedTypeSpec(entry.Swift)), $"{entry.Namespace}.{entry.Name}"));
    }

    [Theory]
    [InlineData("UIKit.UIImage", "UIKit.UIImage")]
    [InlineData("UIKit.UIView", "UIKit.UIView")]
    [InlineData("AppKit.NSImage", "AppKit.NSImage")]
    [InlineData("CoreImage.CIImage", "CoreImage.CIImage")]
    [InlineData("AVFoundation.AVPlayer", "AVFoundation.AVPlayer")]
    [InlineData("PassKit.PKPaymentAuthorizationResult", "PassKit.PKPaymentAuthorizationResult")]
    [InlineData("Foundation.URLResponse", "Foundation.NSUrlResponse")]
    [InlineData("Foundation.HTTPURLResponse", "Foundation.NSHttpUrlResponse")]
    [InlineData("Foundation.URLSession", "Foundation.NSUrlSession")]
    public void ObjCClassLookupEntryPoints_AgreeWithoutDegradation(string swiftType, string managedType)
    {
        var db = new TypeDatabase();
        var spec = new NamedTypeSpec(swiftType);
        var record = db.GetTypeRecordOrAnyType(spec);

        AssertBridgedClass(record, managedType);
        AssertResolved(db, spec, record);
    }

    // --- Per-module ObjC-prefix gate for existential filtering ---
    //
    // Existential filtering used to drop every protocol whose module was in the
    // autoBridge set, regardless of whether the protocol's name matched that
    // module's declared `objcPrefixes`. Concrete repro: `RealityKit.MultipeerConnectivityService`
    // returning `any RealityFoundation.SynchronizationPeerID` — the protocol
    // collapses onto the RealityKit umbrella via `@_implementationOnly` and the
    // raw filter wrongly classified it as ObjC, leaving zero effective protocols
    // and tripping `B6 UnsupportedExistential` in `MemberEmissionValidator`.
    //
    // Fix shape: introduce a NARROW helper, `IsObjCExistentialBridgedProtocol`,
    // that delegates to `AppleFrameworkRegistry.IsObjCBridgedTypeName` and is
    // used ONLY at existential-filter and parity-guard sites
    // (ExistentialHandler.GetEffectiveProtocols / QualifyProxyClassName, the
    // five `Count(p => !IsObjCModuleType(p))` parity checks across
    // WitnessDispatchEmitter / ProtocolExtensionEmitter / BoundGenericsHandler /
    // ClosureHandler, and `WitnessDispatchEmitter.GetSwiftExistentialTypeName`).
    // The BROAD `IsObjCModuleType` and `IsObjCClassSwiftType` are deliberately
    // left unchanged so umbrella-collapsed real ObjC types (e.g.
    // `RealityKit.Entity`, which collapses from `RealityFoundation.Entity`) keep
    // their synthetic ObjCBridged record from `ObjCBridgingStrategy` and route
    // through `ExtensionMarshallingHelper` / namespace-emission unchanged.

    [Theory]
    // RealityKit (declares ["RE"]) — Swift-only protocols/classes whose names
    // don't start with RE must NOT be classified as ObjC by the narrow gate.
    [InlineData("RealityKit.SynchronizationPeerID", false)]
    [InlineData("RealityKit.MultipeerConnectivityService", false)]
    [InlineData("RealityKit.Entity", false)]
    // MultipeerConnectivity (declares ["MC"]) — MCSession matches; SessionState
    // (a Swift-only inner type) does not.
    [InlineData("MultipeerConnectivity.MCSession", true)]
    [InlineData("MultipeerConnectivity.SessionState", false)]
    // Foundation (declares ["NS"]) — LocalizedError is a Swift-only protocol
    // and was previously misclassified as ObjC by the broad path. The narrow
    // gate also recognises Foundation's NS-prefix-dropped overlay names via
    // typeRemaps (URLSession → NSURLSession, Bundle → NSBundle, etc.).
    [InlineData("Foundation.LocalizedError", false)]
    [InlineData("Foundation.NSString", true)]
    [InlineData("Foundation.URLSession", true)]
    // AVFoundation (declares ["AV"]) — AVPlayer matches; a Swift-only protocol
    // would not.
    [InlineData("AVFoundation.AVPlayer", true)]
    // AppKit (no declared prefix list) — preserves the autoBridge fallback so
    // existing AppKit consumers don't regress.
    [InlineData("AppKit.NSImage", true)]
    public void IsObjCExistentialBridgedProtocol_PerModulePrefixGate(string moduleQualifiedName, bool expected)
    {
        var typeSpec = new NamedTypeSpec(moduleQualifiedName);
        Assert.Equal(expected, TypeDatabaseExtensions.IsObjCExistentialBridgedProtocol(typeSpec));
    }

    [Theory]
    // The BROAD `IsObjCModuleType` must still classify umbrella-collapsed real
    // ObjC types as ObjC so `ObjCBridgingStrategy` keeps synthesising
    // `Kind=Class` records for them. Without this, the standalone RealityKit
    // build re-emits `RealityFoundation.IHasCollision` references that fail to
    // resolve at compile time.
    [InlineData("RealityKit.Entity", true)]
    [InlineData("RealityKit.SynchronizationPeerID", true)]
    [InlineData("Foundation.LocalizedError", true)]
    [InlineData("AppKit.NSImage", true)]
    [InlineData("MultipeerConnectivity.MCSession", true)]
    public void IsObjCModuleType_BroadAutoBridgePreserved(string moduleQualifiedName, bool expected)
    {
        var typeSpec = new NamedTypeSpec(moduleQualifiedName);
        Assert.Equal(expected, TypeDatabaseExtensions.IsObjCModuleType(typeSpec));
    }

    [Fact]
    public void FoundationOverlayAndStringConstants_ResolveToManagedClasses()
    {
        var db = new TypeDatabase();
        (string Swift, string Namespace, string Name)[] expected =
        [
            ("Foundation.Bundle", "Foundation", "NSBundle"),
            ("Foundation.NotificationCenter", "Foundation", "NSNotificationCenter"),
            ("Foundation.UserDefaults", "Foundation", "NSUserDefaults"),
            ("Foundation.Timer", "Foundation", "NSTimer"),
            ("Foundation.RunLoop", "Foundation", "NSRunLoop"),
            ("Foundation.Operation", "Foundation", "NSOperation"),
            ("Foundation.OperationQueue", "Foundation", "NSOperationQueue"),
            ("Foundation.BlockOperation", "Foundation", "NSBlockOperation"),
            ("Foundation.ProcessInfo", "Foundation", "NSProcessInfo"),
            ("Foundation.Thread", "Foundation", "NSThread"),
            ("Foundation.FileManager", "Foundation", "NSFileManager"),
            ("Foundation.FileHandle", "Foundation", "NSFileHandle"),
            ("Foundation.UndoManager", "Foundation", "NSUndoManager"),
            ("Foundation.Progress", "Foundation", "NSProgress"),
            ("Foundation.Scanner", "Foundation", "NSScanner"),
            ("Foundation.NumberFormatter", "Foundation", "NSNumberFormatter"),
            ("Foundation.DateFormatter", "Foundation", "NSDateFormatter"),
            ("Foundation.InputStream", "Foundation", "NSInputStream"),
            ("Foundation.OutputStream", "Foundation", "NSOutputStream"),
            ("Foundation.Stream", "Foundation", "NSStream"),
            ("Foundation.NSData", "Foundation", "NSData"),
            ("Foundation.URLSession", "Foundation", "NSUrlSession"),
            ("Foundation.URLSessionTask", "Foundation", "NSUrlSessionTask"),
            ("Foundation.URLSessionDataTask", "Foundation", "NSUrlSessionDataTask"),
            ("Foundation.URLSessionDownloadTask", "Foundation", "NSUrlSessionDownloadTask"),
            ("Foundation.URLSessionUploadTask", "Foundation", "NSUrlSessionUploadTask"),
            ("Foundation.URLSessionStreamTask", "Foundation", "NSUrlSessionStreamTask"),
            ("Foundation.URLSessionWebSocketTask", "Foundation", "NSUrlSessionWebSocketTask"),
            ("Foundation.URLSessionConfiguration", "Foundation", "NSUrlSessionConfiguration"),
            ("Foundation.URLSessionTaskMetrics", "Foundation", "NSUrlSessionTaskMetrics"),
            ("Foundation.URLSessionTaskTransactionMetrics", "Foundation", "NSUrlSessionTaskTransactionMetrics"),
            ("Foundation.URLResponse", "Foundation", "NSUrlResponse"),
            ("Foundation.HTTPURLResponse", "Foundation", "NSHttpUrlResponse"),
            ("Foundation.CachedURLResponse", "Foundation", "NSCachedUrlResponse"),
            ("Foundation.URLAuthenticationChallenge", "Foundation", "NSUrlAuthenticationChallenge"),
            ("Foundation.URLCredential", "Foundation", "NSUrlCredential"),
            ("Foundation.URLCredentialStorage", "Foundation", "NSUrlCredentialStorage"),
            ("Foundation.URLProtectionSpace", "Foundation", "NSUrlProtectionSpace"),
            ("Foundation.URLCache", "Foundation", "NSUrlCache"),
            ("Foundation.URLProtocol", "Foundation", "NSUrlProtocol"),
            ("Foundation.URLConnection", "Foundation", "NSUrlConnection"),
            ("Foundation.URLSessionWebSocketTask.Message", "Foundation", "NSUrlSessionWebSocketMessage"),
            ("Foundation.HTTPCookie", "Foundation", "NSHttpCookie"),
            ("Foundation.HTTPCookieStorage", "Foundation", "NSHttpCookieStorage"),
            ("Foundation.JSONSerialization", "Foundation", "NSJsonSerialization"),
            ("Foundation.NSURL", "Foundation", "NSUrl"),
            ("Foundation.NSUUID", "Foundation", "NSUuid"),
            ("AVFoundation.AVURLAsset", "AVFoundation", "AVUrlAsset"),
            ("AVFoundation.AVMIDIPlayer", "AVFoundation", "AVMidiPlayer"),
            ("QuartzCore.CALayerContentsGravity", "Foundation", "NSString"),
            ("QuartzCore.CAMediaTimingFunctionName", "Foundation", "NSString"),
            ("QuartzCore.CATransitionType", "Foundation", "NSString"),
            ("QuartzCore.CATransitionSubtype", "Foundation", "NSString"),
            ("QuartzCore.CAContentsFormat", "Foundation", "NSString"),
            ("QuartzCore.CACornerCurve", "Foundation", "NSString"),
            ("QuartzCore.CAGradientLayerType", "Foundation", "NSString"),
            ("QuartzCore.CATextLayerAlignmentMode", "Foundation", "NSString"),
            ("QuartzCore.CATextLayerTruncationMode", "Foundation", "NSString"),
            ("QuartzCore.CAScroll", "Foundation", "NSString"),
            ("QuartzCore.CADynamicRange", "Foundation", "NSString"),
            ("QuartzCore.CAToneMapMode", "Foundation", "NSString"),
            ("AVFoundation.AVMediaType", "Foundation", "NSString"),
            ("AVFoundation.AVFileType", "Foundation", "NSString"),
            ("AVFoundation.AVLayerVideoGravity", "Foundation", "NSString"),
            ("AVFoundation.AVCaptureDevice.DeviceType", "Foundation", "NSString"),
        ];

        Assert.All(expected, entry => AssertBridgedClass(
            db.GetTypeRecordOrAnyType(new NamedTypeSpec(entry.Swift)), $"{entry.Namespace}.{entry.Name}"));
    }

    [Fact]
    public void AppleValuesAndExcludedModules_ResolveToAnyTypeWithoutXml()
    {
        var db = new TypeDatabase();
        string[] excluded =
        [
            "Foundation.Data",
            "Foundation.URL",
            "Foundation.UUID",
            "Foundation.URLError",
            "Foundation.URLError.Code",
            "Foundation.URLComponents",
            "Foundation.URLQueryItem",
            "Foundation.URLRequest",
            "Foundation.DateInterval",
            "Foundation.Calendar",
            "Foundation.Locale",
            "Foundation.TimeZone",
            "Foundation.Notification",
            "Foundation.Notification.Name",
            "Foundation.Measurement",
            "Foundation.CharacterSet",
            "Foundation.Decimal",
            "Foundation.NSRange",
            "Foundation.Date",
            "Foundation.IndexSet",
            "Foundation.ComparisonResult",
            "Foundation.IndexPath",
            "Foundation.JSONEncoder",
            "Foundation.JSONDecoder",
            "Foundation.NSNotification.Name",
            "Foundation.objc_AssociationPolicy",
            "Foundation.Date.ComponentsFormatStyle",
            "Foundation.Decimal.FormatStyle.Currency",
            "UIKit.UIEdgeInsets",
            "UIKit.UIOffset",
            "UIKit.UIFloatRange",
            "UIKit.NSDirectionalEdgeInsets",
            "SceneKit.SCNVector3",
            "SceneKit.SCNVector4",
            "SceneKit.SCNMatrix4",
            "MapKit.MKCoordinateRegion",
            "MapKit.MKCoordinateSpan",
            "MapKit.MKMapRect",
            "MapKit.MKMapPoint",
            "MapKit.MKMapSize",
            "ARKit.ARRaycastQuery",
            "AVFoundation.AVAudioFramePosition",
            "AVFoundation.AVAudioFrameCount",
            "AVFoundation.AVAudioPacketCount",
            "AVFoundation.AVAudioChannelCount",
            "CoreData.NSFetchRequestResultType",
            "UIKit.UILayoutPriority",
            "UIKit.NSTextAlignment",
            "UIKit.UIUserInterfaceLayoutDirection",
            "UIKit.UIRectEdge",
            "UIKit.UIRectCorner",
            "UIKit.UIInterfaceOrientation",
            "UIKit.UIBackgroundRefreshStatus",
            "UIKit.UIInterfaceOrientationMask",
            "UIKit.UIUserInterfaceIdiom",
            "UIKit.UISemanticContentAttribute",
            "UIKit.NSLineBreakMode",
            "UIKit.UITextAutocapitalizationType",
            "UIKit.UITextAutocorrectionType",
            "UIKit.UITextSpellCheckingType",
            "UIKit.UIReturnKeyType",
            "UIKit.UIDataDetectorTypes",
            "UIKit.UIControl.ContentVerticalAlignment",
            "UIKit.UIControl.ContentHorizontalAlignment",
            "UIKit.UIAccessibilityTraits",
            "AVFoundation.AVCaptureDevice.Position",
            "AVFoundation.AVCaptureDevice.FlashMode",
            "AVFoundation.AVCaptureDevice.TorchMode",
            "AVFoundation.AVPlayer.TimeControlStatus",
            "AVFoundation.AVPlayer.Status",
            "AVFoundation.AVPlayerItem.Status",
            "StoreKit.SKPaymentTransactionState",
            "StoreKit.SKError.Code",
            "StoreKit.SKProduct.PeriodUnit",
            "StoreKit.SKProductDiscount.PaymentMode",
            "CoreBluetooth.CBManagerState",
            "CoreBluetooth.CBManagerAuthorization",
            "CoreBluetooth.CBPeripheralState",
            "CoreBluetooth.CBCharacteristicProperties",
            "CoreBluetooth.CBAttributePermissions",
            "CoreBluetooth.CBCharacteristicWriteType",
            "Metal.MTLOrigin",
            "CoreMotion.CMAcceleration",
            "CoreLocation.CLLocationCoordinate2D",
            "AVFoundation.AVCaptureSession.Preset",
            "AVFoundation.AVCaptureDevice.AutoFocusRangeRestriction",
            "AVFoundation.AVCaptureVideoOrientation",
            "UIKit.NSWritingDirection",
            "UIKit.UIKeyboardType",
            "UIKit.UIImage.ResizingMode",
            "UIKit.UIImage.SymbolScale",
            "UIKit.UIImage.SymbolWeight",
            "UIKit.UIView.AutoresizingMask",
            "UIKit.UIView.AnimationCurve",
            "Foundation.PropertyListDecoder",
            "Foundation.PropertyListEncoder",
            "Foundation.XMLParser",
        ];

        Assert.All(excluded, swiftType =>
            Assert.Equal(TypeDatabaseExtensions.AnyType, db.GetTypeRecordOrAnyType(new NamedTypeSpec(swiftType))));
    }

    // --- Explicit DB registration overrides synthetic records ---

    [Fact]
    public void TryGetTypeRecord_ExplicitDbOverridesSynthetic()
    {
        var typeDatabase = new TypeDatabase();
        var module = new ModuleTypeDatabase("UIKit", "/System/Library/Frameworks/UIKit.framework/UIKit");
        // Register an explicit type record for UIKit.UIImage
        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("UIKit.UIImage");
        module.RegisterType(swiftTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "UIImage"),
            SwiftTypeName = swiftTypeName,
            MetadataAccessor = "$sSo7UIImageCMa",
            Flags = TypeRecordFlags.ObjCBridged | TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class,
        });
        typeDatabase.AddModuleDatabase(module);

        var found = typeDatabase.TryGetTypeRecord(new NamedTypeSpec("UIKit.UIImage"), out var record);

        Assert.True(found);
        Assert.NotNull(record);
        // Explicit registration should be used (namespace "Swift", not "UIKit")
        Assert.Equal("Swift.UIImage", record.CSharpTypeName.FullyQualifiedName);
    }

    [Theory]
    [InlineData("UIKit.UIEdgeInsets")]
    [InlineData("SceneKit.SCNVector3")]
    [InlineData("UIKit.NSTextAlignment")]
    [InlineData("UnknownModule.MissingType")]
    [InlineData("ObjectiveC.Selector")]
    public void UnregisteredTypes_FallBackOrThrowAndReportTheMissingName(string swiftType)
    {
        var db = new TypeDatabase();
        var spec = new NamedTypeSpec(swiftType);

        Assert.Equal(TypeDatabaseExtensions.AnyType, db.GetTypeRecordOrAnyType(spec));
        Assert.Throws<Exception>(() => db.GetTypeRecordOrThrow(spec));
        Assert.False(db.TryGetTypeRecord(spec, out _));
        Assert.True(db.TryGetAnyTypeFallbackInfo(spec, out var fallback));
        Assert.NotNull(fallback);
        Assert.Equal("Type is missing from the type database", fallback.Value.Reason);
        Assert.Equal(swiftType, fallback.Value.SwiftType);
    }

    // --- Foundation remapped value types ---

    [Fact]
    public async Task GetTypeRecordOrAnyType_FoundationRemappedValueType_ReturnsCorrectName()
    {
        (string swiftType, string expectedNamespace, string expectedName)[] expected =
        [
            ("Foundation.URLSession.ResponseDisposition", "Foundation", "NSUrlSessionResponseDisposition"),
            ("Foundation.URLSession.AuthChallengeDisposition", "Foundation", "NSUrlSessionAuthChallengeDisposition"),
            ("Foundation.NSData.WritingOptions", "Foundation", "NSDataWritingOptions"),
            ("Foundation.Operation.QueuePriority", "Foundation", "NSOperationQueuePriority"),
            ("Foundation.URLCredential.Persistence", "Foundation", "NSUrlCredentialPersistence"),
            ("UIKit.UIImage.RenderingMode", "UIKit", "UIImageRenderingMode"),
            ("UIKit.UIView.AnimationOptions", "UIKit", "UIViewAnimationOptions"),
            ("Photos.PHImageContentMode", "Photos", "PHImageContentMode"),
            // QuartzCore value types (namespace remapped to CoreAnimation). Only genuine value-type
            // enums/structs remain here; the CA* NSString typedefs (CAContentsFormat, CACornerCurve,
            // CAGradientLayerType, CATextLayer{Alignment,Truncation}Mode, CAScroll, CADynamicRange,
            // CAToneMapMode) were reclassified as Foundation.NSString ObjC-bridged classes
            // and now live in GetTypeRecordOrAnyType_FoundationClass_ReturnsObjCBridgedRecord.
            ("QuartzCore.CATransform3D", "CoreAnimation", "CATransform3D"),
            ("QuartzCore.CACornerMask", "CoreAnimation", "CACornerMask"),
            ("QuartzCore.CAEdgeAntialiasingMask", "CoreAnimation", "CAEdgeAntialiasingMask"),
            ("QuartzCore.CAAutoresizingMask", "CoreAnimation", "CAAutoresizingMask"),
        ];
        var typeDatabase = await GetReadOnlyDbAsync(
            "FoundationDatabase.xml", "UIKitDatabase.xml", "QuartzCoreDatabase.xml", "PhotosDatabase.xml");

        Assert.All(expected, entry =>
        {
            var (swiftType, expectedNamespace, expectedName) = entry;

            var record = typeDatabase.GetTypeRecordOrAnyType(new NamedTypeSpec(swiftType));

            Assert.NotEqual(TypeDatabaseExtensions.AnyType, record);
            Assert.Equal($"{expectedNamespace}.{expectedName}", record.CSharpTypeName.FullyQualifiedName);
            Assert.True(record.Flags.HasFlag(TypeRecordFlags.Frozen));
            Assert.False((record.Flags & TypeRecordFlags.ObjCBridged) != 0);
        });
    }

    [Fact]
    public async Task FoundationRegularExpressionOptions_ResolvesAsFrozenValue()
    {
        var db = await GetReadOnlyDbAsync("FoundationDatabase.xml");
        var record = db.GetTypeRecordOrAnyType(new NamedTypeSpec("Foundation.NSRegularExpression.Options"));

        Assert.NotEqual(TypeDatabaseExtensions.AnyType, record);
        Assert.Equal("Foundation.NSRegularExpressionOptions", record.CSharpTypeName.FullyQualifiedName);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.Frozen));
    }

    [Fact]
    public void AppleValueTypes_AreExcludedFromObjCMarshalling()
    {
        string[] valueTypes =
        [
            "Foundation.URLSession.ResponseDisposition",
            "Foundation.URLSession.AuthChallengeDisposition",
            "Foundation.RunLoop.Mode",
            "Foundation.FileAttributeKey",
            "UIKit.UIImage.RenderingMode",
            "UIKit.UIView.AnimationOptions",
            "Foundation.NSData.WritingOptions",
            "Photos.PHImageContentMode",
            "UIKit.UITableView.Style",
            "UIKit.UITextField.DidEndEditingReason",
            "UIKit.UISwipeGestureRecognizer.Direction",
            "UIKit.UICollectionView.ScrollDirection",
            "UIKit.UITableViewCell.CellStyle",
            "UIKit.UIGestureRecognizer.State",
            "UIKit.UIAlertController.Style",
            "UIKit.UIAlertAction.Style",
            "UIKit.UIStackView.Alignment",
            "UIKit.UIBarButtonItem.SystemItem",
            "PassKit.PKPaymentButtonType",
            "PassKit.PKPaymentNetwork",
            "Foundation.NSRegularExpression.Options",
            "UIKit.UIKeyboardType",
            // This NS_ENUM marshals by value. Class-bridging it emitted a Handle read that failed with CS0023.
            "UIKit.UIBackgroundRefreshStatus",
            "Foundation.URLSessionWebSocketTask.CloseCode",
            "Foundation.JSONDecoder",
            "Foundation.PropertyListDecoder",
            "Foundation.PropertyListEncoder",
            "Foundation.XMLParser",
        ];

        Assert.All(valueTypes, swiftType =>
            Assert.False(TypeDatabaseExtensions.IsObjCModuleType(new NamedTypeSpec(swiftType)), swiftType));
    }

    [Theory]
    [InlineData("QuartzCore.CALayer")]
    [InlineData("AVFAudio.AVAudioSession")]
    [InlineData("PassKit.PKPayment")]
    [InlineData("PassKit.PKShippingMethod")]
    public void IsObjCModuleType_NamespaceOverrideModules_ReturnsTrue(string swiftType)
    {
        Assert.True(TypeDatabaseExtensions.IsObjCModuleType(new NamedTypeSpec(swiftType)));
    }

    // --- Bare generic type guard tests (WU5) ---

    [Fact]
    public void GetTypeRecordOrAnyType_BareDictionary_ReturnsAnyType()
    {
        var typeDatabase = new TypeDatabase();

        var record = typeDatabase.GetTypeRecordOrAnyType(new NamedTypeSpec("Swift.Dictionary"));

        Assert.Equal(TypeDatabaseExtensions.AnyType, record);
    }

    [Fact]
    public void GetTypeRecordOrAnyType_BoundDictionary_ReturnsRecord()
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Dictionary"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftDictionary"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Dictionary"),
                MetadataAccessor = "$sSDMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);

        var boundDict = new NamedTypeSpec("Swift.Dictionary");
        boundDict.GenericParameters.Add(new NamedTypeSpec("Swift.String"));
        boundDict.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));

        var record = typeDatabase.GetTypeRecordOrAnyType(boundDict);

        Assert.NotEqual(TypeDatabaseExtensions.AnyType, record);
        Assert.Equal("Swift.SwiftDictionary", record.CSharpTypeName.FullyQualifiedName);
    }

    [Fact]
    public void GetTypeRecordOrAnyType_BareArray_ReturnsAnyType()
    {
        var typeDatabase = new TypeDatabase();

        var record = typeDatabase.GetTypeRecordOrAnyType(new NamedTypeSpec("Swift.Array"));

        Assert.Equal(TypeDatabaseExtensions.AnyType, record);
    }

    [Fact]
    public void GetTypeRecordOrAnyType_NonGenericType_ReturnsRecord()
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int32"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Int32"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int32"),
                MetadataAccessor = "$ss5Int32VMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);

        var record = typeDatabase.GetTypeRecordOrAnyType(new NamedTypeSpec("Swift.Int32"));

        Assert.NotEqual(TypeDatabaseExtensions.AnyType, record);
        Assert.Equal("int", record.CSharpTypeName.FullyQualifiedName);
    }

    [Theory]
    [InlineData("Foundation._NSRange", "Foundation.NSRange")]
    [InlineData("Foundation.JSONSerialization.ReadingOptions", "Foundation.NSJsonReadingOptions")]
    [InlineData("Foundation.JSONSerialization.WritingOptions", "Foundation.NSJsonWritingOptions")]
    [InlineData("Foundation.Stream.Event", "Foundation.NSStreamEvent")]
    public async Task FoundationXmlRemappings_ResolveAsFrozenValues(string swiftType, string managedType)
    {
        var db = await GetReadOnlyDbAsync("FoundationDatabase.xml");
        var spec = new NamedTypeSpec(swiftType);
        var record = db.GetTypeRecordOrAnyType(spec);

        Assert.Equal(managedType, record.CSharpTypeName.FullyQualifiedName);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.Frozen));
        Assert.False(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
        AssertResolved(db, spec, record);
    }

    [Fact]
    public async Task GetTypeRecordOrAnyType_NSRange_ReturnsRemappedNotObjCBridged()
    {
        var typeDatabase = await GetReadOnlyDbAsync("FoundationDatabase.xml");

        // Foundation.NSRange (without underscore) is in AppleFrameworkValueTypes → AnyType
        // Foundation._NSRange (with underscore) should remap to Foundation.NSRange
        var rangeRecord = typeDatabase.GetTypeRecordOrAnyType(new NamedTypeSpec("Foundation.NSRange"));
        var underscoreRangeRecord = typeDatabase.GetTypeRecordOrAnyType(new NamedTypeSpec("Foundation._NSRange"));

        Assert.Equal(TypeDatabaseExtensions.AnyType, rangeRecord); // NSRange without underscore → AnyType (no DB entry)
        Assert.NotEqual(TypeDatabaseExtensions.AnyType, underscoreRangeRecord); // _NSRange → remapped
        Assert.Equal("Foundation.NSRange", underscoreRangeRecord.CSharpTypeName.FullyQualifiedName);
    }

    // --- CloseCode value-type remapping test ---
    // Without XML loaded, CloseCode resolves via AppleFrameworkTypeRemappings (Struct fallback).
    // At runtime, FoundationDatabase.xml provides the correct kind="enum" simpleEnum="true" record,
    // which takes priority over the remapping and ensures the emitter uses the integer cast path
    // instead of SwiftObjectHelper<T> (which requires ISwiftObject — invalid for .NET enums).

    [Fact]
    public async Task GetTypeRecordOrAnyType_FoundationRemappedValueType_ReturnsRemappedRecord()
    {
        var typeDatabase = await GetReadOnlyDbAsync("FoundationDatabase.xml");

        // CloseCode is an enum in .NET iOS (NSUrlSessionWebSocketCloseCode), not a class
        var record = typeDatabase.GetTypeRecordOrAnyType(new NamedTypeSpec("Foundation.URLSessionWebSocketTask.CloseCode"));

        Assert.NotEqual(TypeDatabaseExtensions.AnyType, record);
        Assert.Equal("Foundation.NSUrlSessionWebSocketCloseCode", record.CSharpTypeName.FullyQualifiedName);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.Frozen));
        // Must NOT have ObjCBridged flag (this is a value type, not a class)
        Assert.False((record.Flags & TypeRecordFlags.ObjCBridged) != 0);
    }

    // --- Security opaque CF types → IntPtr (loaded from SecurityDatabase.xml) ---

    [Fact]
    public async Task LoadSecurityDatabase_SecTrust_ResolvesToIntPtr()
    {
        var typeDatabase = new TypeDatabase();
        var dbPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Swift", "SecurityDatabase.xml");
        await typeDatabase.LoadModuleDatabaseFromFile(dbPath);

        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("Security.SecTrust");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
        Assert.Equal("System", record!.CSharpTypeName.Namespace);
        Assert.Equal("IntPtr", record.CSharpTypeName.Name);
        Assert.Equal(TypeRecordFlags.Frozen, record.Flags);
        Assert.Equal(TypeRecordKind.Struct, record.Kind);
    }

    [Theory]
    [InlineData("Security.SecCertificate")]
    [InlineData("Security.SecKey")]
    [InlineData("Security.SecIdentity")]
    public async Task LoadSecurityDatabase_OpaqueCFTypes_ResolveToIntPtr(string swiftType)
    {
        var typeDatabase = new TypeDatabase();
        var dbPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Swift", "SecurityDatabase.xml");
        await typeDatabase.LoadModuleDatabaseFromFile(dbPath);

        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName(swiftType);
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
        Assert.Equal("System", record!.CSharpTypeName.Namespace);
        Assert.Equal("IntPtr", record.CSharpTypeName.Name);
    }

    // --- IndexPath → NSIndexPath ObjC-bridged (loaded from FoundationDatabase.xml) ---

    [Fact]
    public async Task LoadFoundationDatabase_IndexPath_ResolvesToObjCBridgeableStruct()
    {
        var typeDatabase = new TypeDatabase();
        var dbPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Swift", "FoundationDatabase.xml");
        await typeDatabase.LoadModuleDatabaseFromFile(dbPath);

        // IndexPath is a Swift value type that bridges to NSIndexPath (an ObjC class). It is
        // modeled as an objcBridgeable struct — NOT an objcBridged class — so a by-value use
        // (e.g. an `inout IndexPath` param) is not marshalled via Unmanaged, which is only valid
        // for reference types. Mirrors the Decimal precedent below.
        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.IndexPath");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
        Assert.Equal("Foundation", record!.CSharpTypeName.Namespace);
        Assert.Equal("NSIndexPath", record.CSharpTypeName.Name);
        Assert.Equal(TypeRecordKind.Struct, record.Kind);
        Assert.False(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.ObjCBridgeable));
        Assert.Equal("Foundation.NSIndexPath", record.NativeTypeName!.FullyQualifiedName);
    }

    #region ConcatWithOverlapDedup

    [Theory]
    [InlineData("UITableViewCell", "CellStyle", "UITableViewCellStyle")]
    [InlineData("UIView", "ContentMode", "UIViewContentMode")]
    [InlineData("UIScrollView", "IndicatorStyle", "UIScrollViewIndicatorStyle")]
    [InlineData("UIStackView", "Alignment", "UIStackViewAlignment")]
    [InlineData("ABC", "CDE", "ABCDE")]
    [InlineData("Hello", "World", "HelloWorld")]
    public void ConcatWithOverlapDedup_VariousCases_ProducesCorrectResult(string first, string second, string expected)
    {
        var result = TypeDatabaseExtensions.ConcatWithOverlapDedup(first, second);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void ConcatWithOverlapDedup_FullOverlap_DeduplicatesCompletely()
    {
        // If second is entirely a suffix of first, second is consumed
        var result = TypeDatabaseExtensions.ConcatWithOverlapDedup("UITableViewCell", "Cell");

        Assert.Equal("UITableViewCell", result);
    }

    [Fact]
    public void ConcatWithOverlapDedup_NoOverlap_SimpleConcatenation()
    {
        var result = TypeDatabaseExtensions.ConcatWithOverlapDedup("UIImage", "RenderingMode");

        Assert.Equal("UIImageRenderingMode", result);
    }

    #endregion

    #region AppleFrameworkSimpleEnumRemappings

    [Fact]
    public async Task TryGetTypeRecord_UIControlState_ReturnsStruct()
    {
        // UIControl.State is an OptionSet (struct), not an enum.
        // Changed from kind="enum" to kind="struct" to fix guard-let compilation error.
        var typeDatabase = await GetReadOnlyDbAsync("UIKitDatabase.xml");

        var found = typeDatabase.TryGetTypeRecord(
            new NamedTypeSpec("UIKit.UIControl.State"), out var record);

        Assert.True(found);
        Assert.NotNull(record);
        Assert.Equal(TypeRecordKind.Struct, record.Kind);
    }

    [Fact]
    public async Task TryGetTypeRecord_FlatUIKitEnum_PreservesName()
    {
        var typeDatabase = await GetReadOnlyDbAsync("UIKitDatabase.xml");

        var found = typeDatabase.TryGetTypeRecord(
            new NamedTypeSpec("UIKit.UIBarStyle"), out var record);

        Assert.True(found);
        Assert.NotNull(record);
        Assert.Equal("UIKit.UIBarStyle", record.CSharpTypeName.FullyQualifiedName);
    }

    [Fact]
    public async Task UIViewContentMode_ResolvesThroughTypeSpecAndRawSwiftName()
    {
        var db = await GetReadOnlyDbAsync("UIKitDatabase.xml");
        const string swiftType = "UIKit.UIView.ContentMode";
        var spec = new NamedTypeSpec(swiftType);
        var rawName = SwiftTypeName.FromModuleQualifiedName(swiftType);

        Assert.True(db.TryGetTypeRecord(spec, out var record));
        Assert.NotNull(record);
        Assert.Equal("UIKit.UIViewContentMode", record.CSharpTypeName.FullyQualifiedName);
        Assert.Equal(TypeRecordKind.Enum, record.Kind);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.SimpleEnum));
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.Frozen));
        Assert.Equal("Int", record.RawValueTypeName);
        Assert.Equal("long", EnumHandler.GetCSharpEnumUnderlyingType(record.RawValueTypeName!));

        AssertResolved(db, spec, record);
        Assert.True(db.TryGetTypeRecord(rawName, out var rawRecord));
        Assert.Equal(record, rawRecord);
        Assert.Equal(record, db.GetTypeRecordOrThrow(rawName));
        Assert.Equal(record, db.GetTypeRecordOrAnyType(rawName));
        Assert.True(db.IsTypeProcessed(rawName));
    }

    #endregion

    #region GetTypeRecordOrAnyType — Unsupported Apple Module Suppression

    [Theory]
    [InlineData("Combine.Publisher")]
    [InlineData("XCTest.XCTestCase")]
    [InlineData("SwiftUICore.View")]
    public async Task GetTypeRecordOrAnyType_UnsupportedAppleModule_ReturnsAnyType(string typeName)
    {
        // Types from unsupported Apple modules (Combine, XCTest, SwiftUICore) without
        // C# stubs must resolve to AnyType so that members referencing them are
        // suppressed. SwiftUICore is the internal split-out of SwiftUI in newer SDKs
        // and must be gated identically to SwiftUI through Path A.
        var typeDatabase = new TypeDatabase();
        var dbPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Swift", "SwiftUIDatabase.xml");
        if (File.Exists(dbPath))
            await typeDatabase.LoadModuleDatabaseFromFile(dbPath);

        var typeSpec = new NamedTypeSpec(typeName);
        var record = typeDatabase.GetTypeRecordOrAnyType(typeSpec);

        Assert.Equal(TypeDatabaseExtensions.AnyType, record);
    }

    [Fact]
    public async Task GetTypeRecordOrAnyType_RegisteredSwiftUIType_ReturnsDatabaseRecord()
    {
        // CQ-6: Registered non-generic SwiftUI types (with C# ISwiftObject stubs)
        // resolve to the database record, NOT AnyType.
        var typeDatabase = new TypeDatabase();
        var dbPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Swift", "SwiftUIDatabase.xml");
        if (File.Exists(dbPath))
            await typeDatabase.LoadModuleDatabaseFromFile(dbPath);

        var typeSpec = new NamedTypeSpec("SwiftUI.AnyView");
        var record = typeDatabase.GetTypeRecordOrAnyType(typeSpec);

        Assert.NotEqual(TypeDatabaseExtensions.AnyType, record);
        Assert.Equal("SwiftUI.AnyView", record.SwiftTypeName.ModuleQualifiedName);
    }

    #endregion

    #region NewAppleFrameworkDatabaseEntries

    // --- UIKit new enum entries resolve correctly when XML is loaded ---

    [Fact]
    public async Task TryGetTypeRecord_NewUIKitEnum_ResolvesCorrectly()
    {
        (string swiftType, string expectedCSharp, TypeRecordKind expectedKind, string expectedRawType)[] expected =
        [
            ("UIKit.NSTextAlignment", "UIKit.UITextAlignment", TypeRecordKind.Enum, "Int"),
            ("UIKit.NSLineBreakMode", "UIKit.UILineBreakMode", TypeRecordKind.Enum, "Int"),
            ("UIKit.NSWritingDirection", "Foundation.NSWritingDirection", TypeRecordKind.Enum, "Int"),
            ("UIKit.UICollectionView.ScrollDirection", "UIKit.UICollectionViewScrollDirection", TypeRecordKind.Enum, "Int"),
            ("UIKit.UIGestureRecognizer.State", "UIKit.UIGestureRecognizerState", TypeRecordKind.Enum, "Int"),
            ("UIKit.UITableView.RowAnimation", "UIKit.UITableViewRowAnimation", TypeRecordKind.Enum, "Int"),
            ("UIKit.UITableViewCell.CellStyle", "UIKit.UITableViewCellStyle", TypeRecordKind.Enum, "Int"),
            ("UIKit.UIAlertAction.Style", "UIKit.UIAlertActionStyle", TypeRecordKind.Enum, "Int"),
            ("UIKit.UIBarButtonItem.SystemItem", "UIKit.UIBarButtonSystemItem", TypeRecordKind.Enum, "Int"),
            ("UIKit.UITabBarItem.SystemItem", "UIKit.UITabBarSystemItem", TypeRecordKind.Enum, "Int"),
            ("UIKit.UIImage.ResizingMode", "UIKit.UIImageResizingMode", TypeRecordKind.Enum, "Int"),
            ("UIKit.UIView.AnimationCurve", "UIKit.UIViewAnimationCurve", TypeRecordKind.Enum, "Int"),
        ];
        var typeDatabase = await GetReadOnlyDbAsync("UIKitDatabase.xml");

        Assert.All(expected, entry =>
        {
            var (swiftType, expectedCSharp, expectedKind, expectedRawType) = entry;

            var found = typeDatabase.TryGetTypeRecord(new NamedTypeSpec(swiftType), out var record);

            Assert.True(found, $"{swiftType} should resolve from UIKitDatabase.xml");
            Assert.NotNull(record);
            Assert.Equal(expectedKind, record.Kind);
            Assert.Equal(expectedCSharp, record.CSharpTypeName.FullyQualifiedName);
            Assert.Equal(expectedRawType, record.RawValueTypeName);
            Assert.True(record.Flags.HasFlag(TypeRecordFlags.Frozen));
            Assert.False(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
        });
    }

    // --- UIKit new struct/options entries resolve correctly ---

    [Fact]
    public async Task TryGetTypeRecord_NewUIKitStruct_ResolvesCorrectly()
    {
        (string swiftType, string expectedCSharp)[] expected =
        [
            ("UIKit.NSDirectionalEdgeInsets", "UIKit.NSDirectionalEdgeInsets"),
            ("UIKit.UIAccessibilityTraits", "UIKit.UIAccessibilityTraits"),
            ("UIKit.UIRectCorner", "UIKit.UIRectCorner"),
            ("UIKit.UIRectEdge", "UIKit.UIRectEdge"),
            ("UIKit.UIDataDetectorTypes", "UIKit.UIDataDetectorType"),
            ("UIKit.UISwipeGestureRecognizer.Direction", "UIKit.UISwipeGestureRecognizerDirection"),
            ("UIKit.UIStackView.Alignment", "UIKit.UIStackViewAlignment"),
            ("UIKit.UIView.AutoresizingMask", "UIKit.UIViewAutoresizing"),
            ("UIKit.UIOffset", "UIKit.UIOffset"),
        ];
        var typeDatabase = await GetReadOnlyDbAsync("UIKitDatabase.xml");

        Assert.All(expected, entry =>
        {
            var (swiftType, expectedCSharp) = entry;

            var found = typeDatabase.TryGetTypeRecord(new NamedTypeSpec(swiftType), out var record);

            Assert.True(found, $"{swiftType} should resolve from UIKitDatabase.xml");
            Assert.NotNull(record);
            Assert.Equal(TypeRecordKind.Struct, record.Kind);
            Assert.Equal(expectedCSharp, record.CSharpTypeName.FullyQualifiedName);
            Assert.True(record.Flags.HasFlag(TypeRecordFlags.Frozen));
            Assert.False(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
        });
    }

    // --- UIKit typedefs over an open raw-value space project onto their raw carrier ---

    [Theory]
    [InlineData("UIKit.UIFont.Weight", SwiftScalarKind.Double, 8)]
    [InlineData("UIKit.UILayoutPriority", SwiftScalarKind.Float, 4)]
    public async Task LayoutOfARawValueTypedef_IsItsRawValue(string swiftType, SwiftScalarKind kind, int size)
    {
        // A transition lowers these by their layout, so a 4-byte int or an 8-byte pointer here
        // would put the value in the wrong register or read past it.
        var typeDatabase = await GetReadOnlyDbAsync("FoundationDatabase.xml", "UIKitDatabase.xml");
        var result = new SwiftLayoutResolver([], typeDatabase).Resolve(new NamedTypeSpec(swiftType));

        var layout = Assert.IsType<SwiftLeafLayout>(result.Layout);
        Assert.Equal(size, layout.Size);
        Assert.Equal(kind, Assert.Single(layout.Leaves).Kind);
    }

    [Fact]
    public async Task LayoutOfAnOptionalRawValueTypedef_FollowsItsRawValue()
    {
        var typeDatabase = await GetReadOnlyDbAsync("FoundationDatabase.xml", "UIKitDatabase.xml");
        var resolver = new SwiftLayoutResolver([], typeDatabase);

        // A CGFloat uses every bit pattern, so nil takes a tag byte after it.
        var weight = Assert.IsType<SwiftLeafLayout>(
            resolver.Resolve(new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("UIKit.UIFont.Weight"))).Layout);
        Assert.Equal(9, weight.Size);

        // The underivable carriers stay underivable inside an Optional.
        var flag = resolver.Resolve(new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Foundation.ObjCBool")));
        Assert.Null(flag.Layout);
        Assert.False(flag.IsIndirect);

        // The standard library's Bool is one lowering everywhere, and nil folds into a spare pattern.
        var stdlib = Assert.IsType<SwiftLeafLayout>(
            resolver.Resolve(new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.Bool"))).Layout);
        Assert.Equal(1, stdlib.Size);
    }

    [Theory]
    // A Bool on iOS, tvOS and arm64 macOS, an Int8 on Mac Catalyst and x86_64 macOS (swiftc lowers
    // it i1 on one and i8 on the other), so no one prediction is right.
    [InlineData("Foundation.ObjCBool")]
    // nint carries both an Int and a pointer (Selector wraps an OpaquePointer, which swiftc lowers ptr).
    [InlineData("Foundation.Selector")]
    public async Task LayoutOfATargetDependentPlatformValue_IsUnderivable(string swiftType)
    {
        var typeDatabase = await GetReadOnlyDbAsync("FoundationDatabase.xml", "UIKitDatabase.xml");
        var result = new SwiftLayoutResolver([], typeDatabase).Resolve(new NamedTypeSpec(swiftType));

        Assert.Null(result.Layout);
        Assert.False(result.IsIndirect);
    }

    [Theory]
    [InlineData("UIKit.UIFont.Weight", "double")]
    [InlineData("UIKit.UILayoutPriority", "float")]
    public async Task TryGetTypeRecord_UIKitRawValueTypedef_ResolvesToRawCarrier(string swiftType, string expectedCSharp)
    {
        // Swift imports these as structs over a CGFloat and a Float that any value inhabits
        // (UIFont.Weight(rawValue: 0.15) is as valid as .bold); the platform binding's types of the
        // same names are int enums of the named constants, which cannot carry them.
        var typeDatabase = await GetReadOnlyDbAsync("UIKitDatabase.xml");

        var found = typeDatabase.TryGetTypeRecord(new NamedTypeSpec(swiftType), out var record);

        Assert.True(found, $"{swiftType} should resolve from UIKitDatabase.xml");
        Assert.Equal(expectedCSharp, record!.CSharpTypeName.FullyQualifiedName);
        Assert.Equal(TypeRecordKind.Struct, record.Kind);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.Frozen));
        Assert.False(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
    }

    // --- UIKit NS_TYPED_ENUM string keys bridge to NSString ---

    [Theory]
    [InlineData("UIKit.UIApplication.LaunchOptionsKey")]
    [InlineData("UIKit.UIApplication.OpenURLOptionsKey")]
    // NSString typedefs whose platform binding numbers the constants as an int enum instead.
    [InlineData("UIKit.UIFont.TextStyle")]
    [InlineData("UIKit.UIContentSizeCategory")]
    [InlineData("Foundation.RunLoop.Mode")]
    public async Task TryGetTypeRecord_UIKitOptionKey_ResolvesToNSString(string swiftType)
    {
        // NS_TYPED_ENUM string keys: the importer surfaces each as a nested struct wrapping an
        // NSString, the same shape as Foundation's NSAttributedString.Key / FileAttributeKey.
        // Modeling them as value-type structs would leak a bogus wire type; unresolved, they cost
        // every member they key (a dictionary parameter or return) its binding.
        var typeDatabase = await GetReadOnlyDbAsync("UIKitDatabase.xml", "FoundationDatabase.xml");

        var found = typeDatabase.TryGetTypeRecord(new NamedTypeSpec(swiftType), out var record);

        Assert.True(found, $"{swiftType} should resolve from its database");
        Assert.NotNull(record);
        Assert.Equal("Foundation.NSString", record!.CSharpTypeName.FullyQualifiedName);
        Assert.Equal(TypeRecordKind.Class, record.Kind);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.RequiresMemoryManagement));
        Assert.False(record.Flags.HasFlag(TypeRecordFlags.Frozen));
    }

    // --- AVFoundation new entries resolve correctly ---

    [Theory]
    [InlineData("AVFoundation.AVCaptureDevice.FlashMode", "AVFoundation.AVCaptureFlashMode")]
    [InlineData("AVFoundation.AVPlayer.Status", "AVFoundation.AVPlayerStatus")]
    public async Task TryGetTypeRecord_NewAVFoundation_ResolvesCorrectly(
        string swiftType, string expectedCSharp)
    {
        var typeDatabase = await GetReadOnlyDbAsync("AVFoundationDatabase.xml");

        var found = typeDatabase.TryGetTypeRecord(new NamedTypeSpec(swiftType), out var record);

        Assert.True(found, $"{swiftType} should resolve from AVFoundationDatabase.xml");
        Assert.NotNull(record);
        Assert.Equal(expectedCSharp, record.CSharpTypeName.FullyQualifiedName);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.Frozen));
    }

    [Theory]
    [InlineData("AVFoundation.AVMediaType")]
    [InlineData("AVFoundation.AVFileType")]
    [InlineData("AVFoundation.AVLayerVideoGravity")]
    [InlineData("AVFoundation.AVCaptureDevice.DeviceType")]
    public async Task TryGetTypeRecord_AVFoundationStringTypedef_ResolvesToNSString(string swiftType)
    {
        // AVMediaType / AVFileType / AVLayerVideoGravity / AVCaptureDevice.DeviceType are
        // `struct X: RawRepresentable` String constant wrappers in the SDK, not value-type enums.
        // Modeling them as blittable structs leaked a bogus wire type; they bridge to
        // Foundation.NSString. The XML-loaded path must agree with the AppleFrameworkRegistry path
        // (covered by FoundationOverlayAndStringConstants_ResolveToManagedClasses).
        var typeDatabase = await GetReadOnlyDbAsync("AVFoundationDatabase.xml");

        var found = typeDatabase.TryGetTypeRecord(new NamedTypeSpec(swiftType), out var record);

        Assert.True(found, $"{swiftType} should resolve from AVFoundationDatabase.xml");
        Assert.NotNull(record);
        Assert.Equal("Foundation.NSString", record!.CSharpTypeName.FullyQualifiedName);
        Assert.Equal(TypeRecordKind.Class, record.Kind);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
    }

    // --- Photos new entries resolve correctly ---

    [Theory]
    [InlineData("Photos.PHAccessLevel", "Photos.PHAccessLevel")]
    [InlineData("Photos.PHAssetMediaType", "Photos.PHAssetMediaType")]
    [InlineData("Photos.PHAssetCollectionType", "Photos.PHAssetCollectionType")]
    public async Task TryGetTypeRecord_NewPhotos_ResolvesCorrectly(
        string swiftType, string expectedCSharp)
    {
        var typeDatabase = await GetReadOnlyDbAsync("PhotosDatabase.xml");

        var found = typeDatabase.TryGetTypeRecord(new NamedTypeSpec(swiftType), out var record);

        Assert.True(found, $"{swiftType} should resolve from PhotosDatabase.xml");
        Assert.NotNull(record);
        Assert.Equal(TypeRecordKind.Enum, record.Kind);
        Assert.Equal(expectedCSharp, record.CSharpTypeName.FullyQualifiedName);
    }

    // --- New framework databases load and resolve correctly ---

    [Fact]
    public async Task TryGetTypeRecord_NewFrameworkDatabase_ResolvesCorrectly()
    {
        (string xmlFile, string swiftType, string expectedCSharp, TypeRecordKind expectedKind)[] expected =
        [
            ("CoreBluetoothDatabase.xml", "CoreBluetooth.CBManagerState", "CoreBluetooth.CBManagerState", TypeRecordKind.Enum),
            ("CoreBluetoothDatabase.xml", "CoreBluetooth.CBCharacteristicProperties", "CoreBluetooth.CBCharacteristicProperties", TypeRecordKind.Struct),
            ("CoreLocationDatabase.xml", "CoreLocation.CLLocationCoordinate2D", "CoreLocation.CLLocationCoordinate2D", TypeRecordKind.Struct),
            ("CoreLocationDatabase.xml", "CoreLocation.CLAuthorizationStatus", "CoreLocation.CLAuthorizationStatus", TypeRecordKind.Enum),
            ("CoreLocationDatabase.xml", "CoreLocation.CLAccuracyAuthorization", "CoreLocation.CLAccuracyAuthorization", TypeRecordKind.Enum),
            ("MapKitDatabase.xml", "MapKit.MKCoordinateRegion", "MapKit.MKCoordinateRegion", TypeRecordKind.Struct),
            ("MapKitDatabase.xml", "MapKit.MKDirectionsTransportType", "MapKit.MKDirectionsTransportType", TypeRecordKind.Struct),
            ("MetalDatabase.xml", "Metal.MTLPixelFormat", "Metal.MTLPixelFormat", TypeRecordKind.Enum),
            ("MetalDatabase.xml", "Metal.MTLSize", "Metal.MTLSize", TypeRecordKind.Struct),
            ("CoreMLDatabase.xml", "CoreML.MLComputeUnits", "CoreML.MLComputeUnits", TypeRecordKind.Enum),
            ("StoreKitDatabase.xml", "StoreKit.SKPaymentTransactionState", "StoreKit.SKPaymentTransactionState", TypeRecordKind.Enum),
            ("StoreKitDatabase.xml", "StoreKit.SKError.Code", "StoreKit.SKError", TypeRecordKind.Enum),
            ("SceneKitDatabase.xml", "SceneKit.SCNVector3", "SceneKit.SCNVector3", TypeRecordKind.Struct),
            // NLLanguage and NLTagScheme were reclassified as Foundation.NSString ObjC-bridged
            // classes (they are String-backed constant typedefs, not value-type enums) — see
            // TryGetTypeRecord_NaturalLanguageStringTypedef_ResolvesToNSString below. Only the genuine
            // value-type enum NLTokenUnit remains a NaturalLanguage struct here.
            ("NaturalLanguageDatabase.xml", "NaturalLanguage.NLTokenUnit", "NaturalLanguage.NLTokenUnit", TypeRecordKind.Struct),
            // Matter — NS_ENUM(uint8_t) and NS_OPTIONS(uint8_t) referenced from MatterSupport's
            // WiFiScanResult. WiFiBand is a real NS_ENUM (kind=enum, rawValueType=UInt8 → byte
            // in generated C#); WiFiSecurity is NS_OPTIONS (kind=struct, no rawValueType) so the
            // consumer's bound type is the OptionSet itself. UInt8 (not Int) matters: the
            // headers use uint8_t, and Int would emit a platform-width long projection that
            // mismatches the wire size of the ObjC enum.
            ("MatterDatabase.xml", "Matter.MTRNetworkCommissioningWiFiBand", "Matter.MTRNetworkCommissioningWiFiBand", TypeRecordKind.Enum),
            ("MatterDatabase.xml", "Matter.MTRNetworkCommissioningWiFiSecurity", "Matter.MTRNetworkCommissioningWiFiSecurity", TypeRecordKind.Struct),
        ];
        var fixtures = await Task.WhenAll(expected.Select(async entry =>
            (Entry: entry, Database: await GetReadOnlyDbAsync(entry.xmlFile))));
        Assert.All(fixtures, fixture =>
        {
            var typeDatabase = fixture.Database;
            var (xmlFile, swiftType, expectedCSharp, expectedKind) = fixture.Entry;

            var found = typeDatabase.TryGetTypeRecord(new NamedTypeSpec(swiftType), out var record);

            Assert.True(found, $"{swiftType} should resolve from {xmlFile}");
            Assert.NotNull(record);
            Assert.Equal(expectedKind, record.Kind);
            Assert.Equal(expectedCSharp, record.CSharpTypeName.FullyQualifiedName);
            Assert.True(record.Flags.HasFlag(TypeRecordFlags.Frozen));
            Assert.False(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
        });
    }

    [Theory]
    [InlineData("NaturalLanguage.NLLanguage")]
    [InlineData("NaturalLanguage.NLTagScheme")]
    public async Task TryGetTypeRecord_NaturalLanguageStringTypedef_ResolvesToNSString(string swiftType)
    {
        // NLLanguage / NLTagScheme are `struct NLLanguage: RawRepresentable` String
        // constant wrappers in the SDK, not C enums. Modeling them as value-type structs leaked a
        // bogus blittable struct; they must bridge to Foundation.NSString like the other String
        // constant typedefs (CALayerContentsGravity etc.). The XML-loaded path must agree with the
        // AppleFrameworkRegistry path (covered by FoundationOverlayAndStringConstants_ResolveToManagedClasses).
        var typeDatabase = await GetReadOnlyDbAsync("NaturalLanguageDatabase.xml");

        var found = typeDatabase.TryGetTypeRecord(new NamedTypeSpec(swiftType), out var record);

        Assert.True(found, $"{swiftType} should resolve from NaturalLanguageDatabase.xml");
        Assert.NotNull(record);
        Assert.Equal("Foundation.NSString", record!.CSharpTypeName.FullyQualifiedName);
        Assert.Equal(TypeRecordKind.Class, record.Kind);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
    }

    [Fact]
    public async Task TryGetTypeRecord_MatterWiFiBand_HasUInt8RawType()
    {
        // The header declares MTRNetworkCommissioningWiFiBand as NS_ENUM(uint8_t).
        // UInt8 in the XML maps to C# byte via EnumHandler.GetCSharpEnumUnderlyingType.
        // Using Int here would be wrong: that maps to long (8 bytes), versus the wire
        // size of 1 byte, and any cross-module @_cdecl wrapper would mismatch.
        var typeDatabase = await GetReadOnlyDbAsync("MatterDatabase.xml");

        Assert.True(typeDatabase.TryGetTypeRecord(
            new NamedTypeSpec("Matter.MTRNetworkCommissioningWiFiBand"), out var record));
        Assert.NotNull(record);
        Assert.Equal("UInt8", record!.RawValueTypeName);
        Assert.Equal("byte", EnumHandler.GetCSharpEnumUnderlyingType(record.RawValueTypeName!));
    }

    // --- Types that previously returned AnyType now resolve when XML is loaded ---

    [Theory]
    [InlineData("Metal.MTLOrigin")]
    [InlineData("CoreLocation.CLLocationCoordinate2D")]
    [InlineData("MapKit.MKCoordinateRegion")]
    public async Task GetTypeRecordOrAnyType_PreviouslyExcludedModuleType_ResolvesWithXml(string swiftType)
    {
        // These types used to return AnyType because their modules had no XML databases.
        // With the new databases loaded, they should resolve to proper type records.
        var typeDatabase = await GetReadOnlyDbAsync(
            "MetalDatabase.xml", "CoreLocationDatabase.xml", "MapKitDatabase.xml");

        var record = typeDatabase.GetTypeRecordOrAnyType(new NamedTypeSpec(swiftType));

        Assert.NotEqual(TypeDatabaseExtensions.AnyType, record);
    }

    // --- Intentional AnyType types still return AnyType even with XML loaded ---

    [Theory]
    [InlineData("Foundation.XMLParser")]
    [InlineData("Foundation.objc_AssociationPolicy")]
    public async Task GetTypeRecordOrAnyType_IntentionalAnyType_StillReturnsAnyType(string swiftType)
    {
        // These types are in valueTypes to prevent ObjC auto-bridging but have no
        // .NET equivalent. They should STILL return AnyType even with Foundation XML loaded.
        var typeDatabase = await GetReadOnlyDbAsync("FoundationDatabase.xml");

        var record = typeDatabase.GetTypeRecordOrAnyType(new NamedTypeSpec(swiftType));

        Assert.Equal(TypeDatabaseExtensions.AnyType, record);
    }

    #endregion

    #region AppleXmlDatabaseRecords

    // --- NSNotification.Name resolves from FoundationDatabase.xml ---

    [Fact]
    public async Task LoadFoundationDatabase_NSNotificationName_ResolvesToNSString()
    {
        var typeDatabase = await GetReadOnlyDbAsync("FoundationDatabase.xml");

        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.NSNotification.Name");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
        Assert.Equal("Foundation", record!.CSharpTypeName.Namespace);
        Assert.Equal("NSString", record.CSharpTypeName.Name);
        Assert.Equal(TypeRecordKind.Class, record.Kind);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
    }

    // --- CharacterSet, Calendar, Decimal resolve from FoundationDatabase.xml ---

    [Fact]
    public async Task LoadFoundationDatabase_CharacterSet_ResolvesToObjCBridgeableStruct()
    {
        var typeDatabase = await GetReadOnlyDbAsync("FoundationDatabase.xml");

        // Swift value type bridging to NSCharacterSet — modeled as an objcBridgeable struct so
        // by-value uses aren't marshalled via Unmanaged (see Decimal/IndexPath precedent).
        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.CharacterSet");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
        Assert.Equal("Foundation", record!.CSharpTypeName.Namespace);
        Assert.Equal("NSCharacterSet", record.CSharpTypeName.Name);
        Assert.Equal(TypeRecordKind.Struct, record.Kind);
        Assert.False(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.ObjCBridgeable));
        Assert.Equal("Foundation.NSCharacterSet", record.NativeTypeName!.FullyQualifiedName);
    }

    [Fact]
    public async Task LoadFoundationDatabase_Calendar_ResolvesToObjCBridgeableStruct()
    {
        var typeDatabase = await GetReadOnlyDbAsync("FoundationDatabase.xml");

        // Swift value type bridging to NSCalendar — modeled as an objcBridgeable struct so
        // by-value uses aren't marshalled via Unmanaged (see Decimal/IndexPath precedent).
        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.Calendar");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
        Assert.Equal("Foundation", record!.CSharpTypeName.Namespace);
        Assert.Equal("NSCalendar", record.CSharpTypeName.Name);
        Assert.Equal(TypeRecordKind.Struct, record.Kind);
        Assert.False(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.ObjCBridgeable));
        Assert.Equal("Foundation.NSCalendar", record.NativeTypeName!.FullyQualifiedName);
    }

    // --- CGBlendMode resolves as simple enum from CoreGraphicsDatabase.xml ---

    [Fact]
    public async Task LoadCoreGraphicsDatabase_CGBlendMode_ResolvesToSimpleEnum()
    {
        var typeDatabase = await GetReadOnlyDbAsync("CoreGraphicsDatabase.xml");

        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("CoreGraphics.CGBlendMode");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
        Assert.Equal("CoreGraphics", record!.CSharpTypeName.Namespace);
        Assert.Equal("CGBlendMode", record.CSharpTypeName.Name);
        Assert.Equal(TypeRecordKind.Enum, record.Kind);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.SimpleEnum));
        Assert.Equal("Int32", record.RawValueTypeName);
    }

    // --- CMTime family resolves from CoreMediaDatabase.xml to the same-layout .NET structs ---

    [Theory]
    [InlineData("CMTime", "$sSo6CMTimeV")]
    [InlineData("CMTimeRange", "$sSo11CMTimeRangeV")]
    [InlineData("CMTimeMapping", "$sSo13CMTimeMappingV")]
    public async Task LoadCoreMediaDatabase_TimeStructs_ResolveToCoreMediaValueTypes(string name, string mangledName)
    {
        // A pointer-sized stand-in (the old System.IntPtr mapping of CMTime) let the generator size a
        // 24-byte native value as 8 bytes, so every by-value read overran its buffer.
        var typeDatabase = await GetReadOnlyDbAsync("CoreMediaDatabase.xml");

        Assert.True(typeDatabase.IsModuleLoaded("CoreMedia"));
        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName($"CoreMedia.{name}");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
        Assert.Equal("CoreMedia", record!.CSharpTypeName.Namespace);
        Assert.Equal(name, record.CSharpTypeName.Name);
        Assert.Equal(TypeRecordKind.Struct, record.Kind);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.Frozen));
        Assert.False(record.Flags.HasFlag(TypeRecordFlags.RequiresMemoryManagement));
        Assert.Equal(mangledName, record.MetadataAccessor);
    }

    // --- SecTrustResultType resolves as uint (System.UInt32 keyword alias) from SecurityDatabase.xml ---

    [Fact]
    public async Task LoadSecurityDatabase_SecTrustResultType_ResolvesToUInt32()
    {
        var typeDatabase = await GetReadOnlyDbAsync("SecurityDatabase.xml");

        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("Security.SecTrustResultType");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
        // System.UInt32 is normalized to C# keyword "uint" (empty namespace)
        Assert.Equal("", record!.CSharpTypeName.Namespace);
        Assert.Equal("uint", record.CSharpTypeName.Name);
        Assert.Equal(TypeRecordKind.Struct, record.Kind);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.Frozen));
    }

    // --- New XML entries don't conflict with existing synthetic ObjC bridge records ---

    [Fact]
    public async Task LoadFoundationDatabase_NewEntries_ResolveViaGetTypeRecordOrAnyType()
    {
        (string swiftType, string expectedNamespace, string expectedName)[] expected =
        [
            ("Foundation.NSNotification.Name", "Foundation", "NSString"),
            ("Foundation.CharacterSet", "Foundation", "NSCharacterSet"),
            ("Foundation.Calendar", "Foundation", "NSCalendar"),
            ("Foundation.JSONEncoder", "Foundation", "NSObject"),
            ("Foundation.JSONDecoder", "Foundation", "NSObject"),
            ("Foundation.PropertyListEncoder", "Foundation", "NSObject"),
            ("Foundation.PropertyListDecoder", "Foundation", "NSObject"),
            // Foundation Swift-overlay classes — typed Foundation.NS* remaps where the
            // counterpart exists cross-platform in the .NET ref assemblies.
            ("Foundation.ByteCountFormatter", "Foundation", "NSByteCountFormatter"),
            ("Foundation.DateComponentsFormatter", "Foundation", "NSDateComponentsFormatter"),
            ("Foundation.DateIntervalFormatter", "Foundation", "NSDateIntervalFormatter"),
            ("Foundation.EnergyFormatter", "Foundation", "NSEnergyFormatter"),
            ("Foundation.FileWrapper", "Foundation", "NSFileWrapper"),
            ("Foundation.ISO8601DateFormatter", "Foundation", "NSIso8601DateFormatter"),
            ("Foundation.LengthFormatter", "Foundation", "NSLengthFormatter"),
            ("Foundation.ListFormatter", "Foundation", "NSListFormatter"),
            ("Foundation.MassFormatter", "Foundation", "NSMassFormatter"),
            ("Foundation.MeasurementFormatter", "Foundation", "NSMeasurementFormatter"),
            ("Foundation.NetService", "Foundation", "NSNetService"),
            ("Foundation.NetServiceBrowser", "Foundation", "NSNetServiceBrowser"),
            ("Foundation.NotificationQueue", "Foundation", "NSNotificationQueue"),
            ("Foundation.PersonNameComponentsFormatter", "Foundation", "NSPersonNameComponentsFormatter"),
            ("Foundation.Pipe", "Foundation", "NSPipe"),
            ("Foundation.Port", "Foundation", "NSPort"),
            ("Foundation.PortMessage", "Foundation", "NSPortMessage"),
            ("Foundation.PropertyListSerialization", "Foundation", "NSPropertyListSerialization"),
            ("Foundation.RelativeDateTimeFormatter", "Foundation", "NSRelativeDateTimeFormatter"),
            ("Foundation.UnitConverter", "Foundation", "NSUnitConverter"),
            ("Foundation.UnitConverterLinear", "Foundation", "NSUnitConverterLinear"),
            ("Foundation.ValueTransformer", "Foundation", "NSValueTransformer"),
            // macOS-conditional types — conservative NSObject pending per-TFM XML routing.
            ("Foundation.DistributedNotificationCenter", "Foundation", "NSObject"),
            ("Foundation.Host", "Foundation", "NSObject"),
            ("Foundation.Process", "Foundation", "NSObject"),
            // Permanent NSObject — no Foundation.NS* counterpart in any ref assembly.
            ("Foundation.MessagePort", "Foundation", "NSObject"),
            ("Foundation.SocketPort", "Foundation", "NSObject"),
            ("Foundation.XMLDocument", "Foundation", "NSObject"),
            ("Foundation.XMLDTD", "Foundation", "NSObject"),
            ("Foundation.XMLDTDNode", "Foundation", "NSObject"),
            ("Foundation.XMLElement", "Foundation", "NSObject"),
            ("Foundation.XMLNode", "Foundation", "NSObject"),
            ("Foundation.Locale", "Foundation", "NSLocale"),
            ("Foundation.Decimal", "Foundation", "NSDecimalNumber"),
        ];
        var typeDatabase = await GetReadOnlyDbAsync("FoundationDatabase.xml");

        Assert.All(expected, entry =>
        {
            var (swiftType, expectedNamespace, expectedName) = entry;

            // Verify GetTypeRecordOrAnyType returns the XML record, not AnyType or synthetic
            var record = typeDatabase.GetTypeRecordOrAnyType(new NamedTypeSpec(swiftType));

            Assert.NotEqual(TypeDatabaseExtensions.AnyType, record);
            Assert.Equal(expectedNamespace, record.CSharpTypeName.Namespace);
            Assert.Equal(expectedName, record.CSharpTypeName.Name);
        });
    }

    #endregion

    #region FoundationTypeDatabase

    // --- JSONEncoder resolves from FoundationDatabase.xml ---

    [Fact]
    public async Task LoadFoundationDatabase_JSONEncoder_ResolvesToObjCBridgedClass()
    {
        var typeDatabase = await GetReadOnlyDbAsync("FoundationDatabase.xml");

        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.JSONEncoder");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
        Assert.Equal("Foundation", record!.CSharpTypeName.Namespace);
        Assert.Equal("NSObject", record.CSharpTypeName.Name);
        Assert.Equal(TypeRecordKind.Class, record.Kind);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
    }

    [Fact]
    public async Task LoadFoundationDatabase_JSONDecoder_ResolvesToObjCBridgedClass()
    {
        var typeDatabase = await GetReadOnlyDbAsync("FoundationDatabase.xml");

        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.JSONDecoder");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
        Assert.Equal("Foundation", record!.CSharpTypeName.Namespace);
        Assert.Equal("NSObject", record.CSharpTypeName.Name);
        Assert.Equal(TypeRecordKind.Class, record.Kind);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
    }

    [Fact]
    public async Task LoadFoundationDatabase_PropertyListEncoder_ResolvesToObjCBridgedClass()
    {
        var typeDatabase = await GetReadOnlyDbAsync("FoundationDatabase.xml");

        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.PropertyListEncoder");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
        Assert.Equal("Foundation", record!.CSharpTypeName.Namespace);
        Assert.Equal("NSObject", record.CSharpTypeName.Name);
        Assert.Equal(TypeRecordKind.Class, record.Kind);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
    }

    [Fact]
    public async Task LoadFoundationDatabase_PropertyListDecoder_ResolvesToObjCBridgedClass()
    {
        var typeDatabase = await GetReadOnlyDbAsync("FoundationDatabase.xml");

        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.PropertyListDecoder");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
        Assert.Equal("Foundation", record!.CSharpTypeName.Namespace);
        Assert.Equal("NSObject", record.CSharpTypeName.Name);
        Assert.Equal(TypeRecordKind.Class, record.Kind);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
    }

    // --- Locale resolves as ObjC-bridged class (bridges to NSLocale) ---

    [Fact]
    public async Task LoadFoundationDatabase_Locale_ResolvesToObjCBridgeableStruct()
    {
        var typeDatabase = await GetReadOnlyDbAsync("FoundationDatabase.xml");

        // Swift value type bridging to NSLocale — modeled as an objcBridgeable struct so
        // by-value uses aren't marshalled via Unmanaged (see Decimal/IndexPath precedent).
        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.Locale");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
        Assert.Equal("Foundation", record!.CSharpTypeName.Namespace);
        Assert.Equal("NSLocale", record.CSharpTypeName.Name);
        Assert.Equal(TypeRecordKind.Struct, record.Kind);
        Assert.False(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.ObjCBridgeable));
        Assert.Equal("Foundation.NSLocale", record.NativeTypeName!.FullyQualifiedName);
    }

    [Fact]
    public async Task LoadFoundationDatabase_Decimal_ResolvesToObjCBridgeableStruct()
    {
        var typeDatabase = await GetReadOnlyDbAsync("FoundationDatabase.xml");

        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.Decimal");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
        Assert.Equal("Foundation", record!.CSharpTypeName.Namespace);
        Assert.Equal("NSDecimalNumber", record.CSharpTypeName.Name);
        Assert.Equal(TypeRecordKind.Struct, record.Kind);
        Assert.False(record.Flags.HasFlag(TypeRecordFlags.Frozen));
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.RequiresMemoryManagement));
        Assert.False(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.ObjCBridgeable));
        Assert.Equal("Foundation.NSDecimalNumber", record.NativeTypeName!.FullyQualifiedName);
    }

    [Fact]
    public void Metatype_ResolvesAsAnyTypeWithoutReportingDegradation()
    {
        // Foundation.Decimal.Type
        var metatype = new NamedTypeSpec("Foundation")
        {
            InnerType = new NamedTypeSpec("Decimal") { InnerType = new NamedTypeSpec("Type") }
        };
        var db = new TypeDatabase();

        Assert.Equal(TypeDatabaseExtensions.AnyType, db.GetTypeRecordOrAnyType(metatype));
        Assert.Equal(TypeDatabaseExtensions.AnyType, db.GetTypeRecordOrThrow(metatype));
        Assert.True(db.TryGetTypeRecord(metatype, out var record));
        Assert.Equal(TypeDatabaseExtensions.AnyType, record);
        Assert.False(db.TryGetAnyTypeFallbackInfo(metatype, out var fallback));
        Assert.Null(fallback);
    }

    // A protocol-composition existential (`any P & Q`) is a ProtocolListTypeSpec. When the
    // existential projection collapses it to `object` (participants with no emitted interface,
    // associated types, a class-bound participant), the composition's protocols are lost from the
    // C# surface, and the TypeSpec overload must report it so the member carries
    // [UnsupportedSwiftType] and SWIFTBIND023 fires, as it does for a degraded `any P`.
    [Fact]
    public void TryGetAnyTypeFallbackInfo_CompositionOfUnknownProtocols_ReportsExistentialFallback()
    {
        var typeDatabase = new TypeDatabase();
        var composition = new ProtocolListTypeSpec(new[]
        {
            new NamedTypeSpec("Unknown.PWithAssoc") { IsAny = true },
            new NamedTypeSpec("Unknown.QWithAssoc") { IsAny = true },
        });

        var isFallback = typeDatabase.TryGetAnyTypeFallbackInfo((TypeSpec)composition, out var fallbackInfo);

        Assert.True(isFallback);
        Assert.Equal(TypeDatabaseExtensions.AnyTypeFallbackInfo.ExistentialFallbackReason, fallbackInfo!.Value.Reason);
        Assert.Equal(composition.ToString(), fallbackInfo.Value.SwiftType);
    }

    [Theory]
    [InlineData(TypeRecordFlags.HasAssociatedTypes)]
    [InlineData(TypeRecordFlags.HasSelfRequirement)]
    public void TryGetAnyTypeFallbackInfo_CompositionWithAssociatedTypeProtocol_ReportsExistentialFallback(TypeRecordFlags flags)
    {
        var typeDatabase = CompositionDatabase(("Plain", TypeRecordFlags.None), ("Tagged", flags));
        var composition = Composition("Sample.Tagged", "Sample.Plain");

        Assert.True(typeDatabase.TryGetAnyTypeFallbackInfo((TypeSpec)composition, out var fallbackInfo));
        Assert.Equal(TypeDatabaseExtensions.AnyTypeFallbackInfo.ExistentialFallbackReason, fallbackInfo!.Value.Reason);
    }

    [Fact]
    public void TryGetAnyTypeFallbackInfo_ClassBoundComposition_ReportsExistentialFallback()
    {
        // `any AnyObject & P` is a class existential; no carrier projects it as IP, so it is object.
        var typeDatabase = CompositionDatabase(("Plain", TypeRecordFlags.None));
        var composition = Composition("Swift.AnyObject", "Sample.Plain");

        Assert.True(typeDatabase.TryGetAnyTypeFallbackInfo((TypeSpec)composition, out _));
    }

    [Theory]
    [InlineData("Sample.Plain", "Swift.Sendable")] // one protocol left after the marker: IPlain
    [InlineData("Sample.Plain", "Sample.Other")]   // a composition interface: IPlainAndOther
    public void TryGetAnyTypeFallbackInfo_CompositionWithAnInterface_ReportsNothing(string first, string second)
    {
        var typeDatabase = CompositionDatabase(("Plain", TypeRecordFlags.None), ("Other", TypeRecordFlags.None));

        Assert.False(typeDatabase.TryGetAnyTypeFallbackInfo((TypeSpec)Composition(first, second), out var fallbackInfo));
        Assert.Null(fallbackInfo);
    }

    [Theory]
    [InlineData("")]                              // Any
    [InlineData("Swift.AnyObject&Swift.Sendable")] // AnyObject & Sendable
    public void TryGetAnyTypeFallbackInfo_CompositionWithNoProtocolToLose_ReportsNothing(string names)
    {
        // object is the honest type of Any, a pure-marker existential and AnyObject: nothing was lost.
        var composition = Composition(names.Split('&', StringSplitOptions.RemoveEmptyEntries));
        Assert.False(new TypeDatabase().TryGetAnyTypeFallbackInfo((TypeSpec)composition, out _));
    }

    private static ProtocolListTypeSpec Composition(params string[] names)
        => new(names.Select(n => new NamedTypeSpec(n) { IsAny = true }));

    private static TypeDatabase CompositionDatabase(params (string Name, TypeRecordFlags Flags)[] protocols)
    {
        var db = new TypeDatabase();
        var module = new ModuleTypeDatabase("Sample", "/tmp/Sample.dylib");
        foreach (var (name, flags) in protocols)
        {
            var swiftName = SwiftTypeName.FromModuleQualifiedName($"Sample.{name}");
            module.RegisterType(swiftName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Sample", $"I{name}"),
                SwiftTypeName = swiftName,
                MetadataAccessor = string.Empty,
                Flags = flags,
                Kind = TypeRecordKind.Protocol,
            });
        }
        db.AddModuleDatabase(module);
        return db;
    }

    // --- ComparisonResult resolves as simple enum ---

    [Fact]
    public async Task LoadFoundationDatabase_ComparisonResult_ResolvesToSimpleEnum()
    {
        var typeDatabase = await GetReadOnlyDbAsync("FoundationDatabase.xml");

        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.ComparisonResult");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
        Assert.Equal("Foundation", record!.CSharpTypeName.Namespace);
        Assert.Equal("NSComparisonResult", record.CSharpTypeName.Name);
        Assert.Equal(TypeRecordKind.Enum, record.Kind);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.SimpleEnum));
        Assert.Equal("Int", record.RawValueTypeName);
    }

    // --- CoreMedia.CMSampleBuffer (CFTypeRef-backed class, mirrors CTFont) ---
    // Regression scaffold: without this entry, any property typed `CMSampleBuffer`
    // silently tombstones the enclosing type.

    [Fact]
    public async Task LoadCoreMediaDatabase_CMSampleBuffer_ResolvesAsObjCBridgedClass()
    {
        var typeDatabase = await GetReadOnlyDbAsync("CoreMediaDatabase.xml");

        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("CoreMedia.CMSampleBuffer");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
        Assert.Equal("CoreMedia", record!.CSharpTypeName.Namespace);
        Assert.Equal("CMSampleBuffer", record.CSharpTypeName.Name);
        Assert.Equal(TypeRecordKind.Class, record.Kind);
        Assert.Equal("$sSo17CMSampleBufferRefa", record.MetadataAccessor);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.ObjCBridged));
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.RequiresMemoryManagement));
        Assert.False(record.Flags.HasFlag(TypeRecordFlags.Frozen));
    }

    // --- Actor metadata reachability: marker protocols + _Concurrency stubs ---
    //
    // Custom global-actor-isolated types declare
    // conformance to the four compile-time marker protocols (Sendable / Copyable /
    // Escapable / SendableMetatype) and to _Concurrency.Actor, plus an implicit
    // unownedExecutor property returning _Concurrency.UnownedSerialExecutor. Before
    // the typedb stubs landed, none of those protocol/type names had TypeRecords:
    //   * The marker protocols were silently dropped from emission via
    //     ShouldEmitConformance because TryGetTypeRecord returned false.
    //   * UnownedSerialExecutor failed lookup so MemberEmissionValidator.CanEmitProperty
    //     rejected the unownedExecutor accessor with SkipReason.UnsupportedType — the
    //     accessor symbol needed to wire `assumeIsolated` against was hidden.
    //
    // These tests pin the database registrations down so the actor-isolated-thunk
    // work can rely on stable metadata, and so a regression that drops the entries (e.g.
    // an XML refactor that loses the entity blocks) breaks here instead of in some
    // distant emitter codepath.

    [Theory]
    [InlineData("Swift.Sendable",         "$ss8SendableMp")]
    [InlineData("Swift.Copyable",         "$ss8CopyableMp")]
    [InlineData("Swift.Escapable",        "$ss9EscapableMp")]
    [InlineData("Swift.SendableMetatype", "$ss16SendableMetatypeMp")]
    public async Task LoadSwiftDatabase_MarkerProtocol_ResolvesWithDescriptorAndIsRuntimeOnly(
        string moduleQualifiedName, string expectedDescriptorSymbol)
    {
        // The marker protocols must be reachable as TypeRecords (so ShouldEmitConformance
        // doesn't drop them) AND must be flagged as well-known runtime protocols (so they
        // never project to a public C# interface — they have no witness table).
        var typeDatabase = await GetReadOnlyDbAsync("SwiftDatabase.xml");

        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName(moduleQualifiedName);
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record),
            $"{moduleQualifiedName} must be registered in SwiftDatabase.xml.");
        Assert.Equal(TypeRecordKind.Protocol, record!.Kind);
        Assert.Equal(expectedDescriptorSymbol, record.ProtocolDescriptorSymbol);
        Assert.True(TypeDatabaseExtensions.IsWellKnownRuntimeProtocol(record),
            $"{moduleQualifiedName} must be classified as well-known so it is filtered out " +
            "of the C# interface surface — these markers are metadata-only.");
    }

    /// <summary>
    /// Encodable and Decodable have neither associated types nor a Self requirement, and their
    /// records say so; what keeps a generic-parameter constraint on them off the C# constraint path
    /// is the routing predicate alone, because their marker interfaces are not implemented by the
    /// standard-library types Swift accepts for them.
    /// </summary>
    [Theory]
    [InlineData("Swift.Encodable", "$sSEMp", "ISwiftEncodable")]
    [InlineData("Swift.Decodable", "$sSeMp", "ISwiftDecodable")]
    public async Task LoadSwiftDatabase_CodingProtocol_HasNoAssociatedTypesAndRoutesThroughItsDescriptor(
        string moduleQualifiedName, string expectedDescriptorSymbol, string expectedInterface)
    {
        var typeDatabase = await GetReadOnlyDbAsync("SwiftDatabase.xml");

        Assert.True(typeDatabase.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName(moduleQualifiedName), out var record));
        Assert.Equal(TypeRecordKind.Protocol, record!.Kind);
        Assert.Equal(expectedDescriptorSymbol, record.ProtocolDescriptorSymbol);
        Assert.Equal("Swift", record.CSharpTypeName.Namespace);
        Assert.Equal(expectedInterface, record.CSharpTypeName.Name);
        Assert.False(record.Flags.HasFlag(TypeRecordFlags.HasAssociatedTypes), "the coding protocols declare no associated type");
        Assert.False(record.Flags.HasFlag(TypeRecordFlags.HasSelfRequirement), "the coding protocols have no Self requirement");
        Assert.True(TypeDatabaseExtensions.ReachesWitnessTableOnlyThroughDescriptor(record),
            "a constraint on a coding protocol is resolved through the runtime descriptor, not a C# interface constraint");
        Assert.False(TypeDatabaseExtensions.IsWellKnownRuntimeProtocol(record));
    }

    [Theory]
    [InlineData(TypeRecordFlags.None, false)]
    [InlineData(TypeRecordFlags.HasAssociatedTypes, true)]
    [InlineData(TypeRecordFlags.HasSelfRequirement, true)]
    [InlineData(TypeRecordFlags.HasMethodSelfTypeParams, false)]
    public void ReachesWitnessTableOnlyThroughDescriptor_FollowsTheInterfaceShape(TypeRecordFlags flags, bool expected)
    {
        var record = new TypeRecord
        {
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Shapes.Drawable"),
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Shapes", "IDrawable"),
            MetadataAccessor = "",
            Kind = TypeRecordKind.Protocol,
            Flags = flags,
        };
        Assert.Equal(expected, TypeDatabaseExtensions.ReachesWitnessTableOnlyThroughDescriptor(record));
    }

    [Fact]
    public async Task LoadConcurrencyDatabase_Actor_ResolvesAsClassBoundProtocol()
    {
        // _Concurrency.Actor is the protocol every `actor` type conforms to. The XML
        // entry exists purely so the typedb can resolve the conformance — IsActor on
        // ClassDecl is set independently from the raw $sScA mangled-name check, but
        // the conformance still has to round-trip through ShouldEmitConformance.
        var typeDatabase = await GetReadOnlyDbAsync("_ConcurrencyDatabase.xml");

        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("_Concurrency.Actor");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record),
            "_Concurrency.Actor must be registered in _ConcurrencyDatabase.xml.");
        Assert.Equal(TypeRecordKind.Protocol, record!.Kind);
        Assert.Equal("$sScAMp", record.ProtocolDescriptorSymbol);
        Assert.True(TypeDatabaseExtensions.IsWellKnownRuntimeProtocol(record),
            "_Concurrency.Actor must be filtered from the C# interface surface — " +
            "actor adoption is implicit via the `actor` keyword, not via an interface.");
    }

    [Fact]
    public async Task LoadConcurrencyDatabase_GlobalActor_ResolvesWithAssociatedTypeFlag()
    {
        // GlobalActor carries an `ActorType` associated type. The hasAssociatedTypes
        // attribute is what causes ShouldEmitConformance to skip it — without this flag, the PAT
        // fallback path would key the conformance on typeof(object) and emit a junk
        // IExistentialBoxable on every @globalActor-isolated type.
        var typeDatabase = await GetReadOnlyDbAsync("_ConcurrencyDatabase.xml");

        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("_Concurrency.GlobalActor");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record),
            "_Concurrency.GlobalActor must be registered in _ConcurrencyDatabase.xml.");
        Assert.Equal(TypeRecordKind.Protocol, record!.Kind);
        Assert.Equal("$ss11GlobalActorMp", record.ProtocolDescriptorSymbol);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.HasAssociatedTypes),
            "GlobalActor's ActorType associated type must surface as HasAssociatedTypes " +
            "so PAT-aware emission paths skip it.");
    }

    [Fact]
    public async Task LoadConcurrencyDatabase_UnownedSerialExecutor_ResolvesAsFrozen16ByteStruct()
    {
        // The implicit `var unownedExecutor: UnownedSerialExecutor { get }` accessor
        // every actor carries returns this struct. Before the registration landed,
        // TryGetTypeRecord("_Concurrency.UnownedSerialExecutor") returned false and
        // MemberEmissionValidator.CanEmitProperty dropped the accessor with
        // SkipReason.UnsupportedType — meaning the actor-isolated thunk had no executor
        // accessor symbol to wire `assumeIsolated` against. The 16-byte size mirrors Swift's frozen
        // {executor pointer, witness pointer} layout; the C# mirror in
        // Swift.Runtime.UnownedSerialExecutor is also a 16-byte sequential struct.
        var typeDatabase = await GetReadOnlyDbAsync("_ConcurrencyDatabase.xml");

        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("_Concurrency.UnownedSerialExecutor");
        Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record),
            "_Concurrency.UnownedSerialExecutor must be registered in _ConcurrencyDatabase.xml.");
        Assert.Equal(TypeRecordKind.Struct, record!.Kind);
        Assert.True(record.Flags.HasFlag(TypeRecordFlags.Frozen),
            "UnownedSerialExecutor is a frozen struct in Swift; if this regresses to non-frozen " +
            "the marshaller will indirect through a buffer instead of inline-marshalling 16 bytes.");
        Assert.Equal("Swift.Runtime", record.CSharpTypeName.Namespace);
        Assert.Equal("UnownedSerialExecutor", record.CSharpTypeName.Name);
    }

    #endregion

    #region IsPointerType — pointer-predicate consolidation (S12)

    [Theory]
    [InlineData("Swift.OpaquePointer")]
    [InlineData("Swift.UnsafePointer")]
    [InlineData("Swift.UnsafeMutablePointer")]
    [InlineData("Swift.UnsafeRawPointer")]
    [InlineData("Swift.UnsafeMutableRawPointer")]
    [InlineData("Builtin.RawPointer")]
    public void IsPointerType_PointerName_ReturnsTrue(string pointerName)
    {
        // The six Swift pointer names live once in AppleFrameworkRegistry.IsPointerType (the documented
        // single source of truth); TypeDatabaseExtensions.IsPointerType is the NamedTypeSpec-typed
        // convenience that delegates to it after the S12 consolidation deleted the BoundGenericsHandler /
        // ClosureHandler / ClosureEmitter private copies. If a name drops out of the set, this goes red.
        Assert.True(TypeDatabaseExtensions.IsPointerType(new NamedTypeSpec(pointerName)));
    }

    [Theory]
    [InlineData("Swift.Int")]
    [InlineData("Swift.String")]
    [InlineData("Foundation.Data")]
    [InlineData("Swift.UnsafeBufferPointer")] // a buffer pointer is NOT in the raw-pointer set
    public void IsPointerType_NonPointerName_ReturnsFalse(string name)
    {
        Assert.False(TypeDatabaseExtensions.IsPointerType(new NamedTypeSpec(name)));
    }

    [Fact]
    public void IsPointerType_Null_ReturnsFalse()
    {
        // The convenience wrapper was widened to NamedTypeSpec? during the S12 consolidation so it
        // subsumes ClosureHandler's old nullable predicate — the `innerTypeSpec as NamedTypeSpec` call
        // site can pass null. Null must degrade to false, never throw.
        Assert.False(TypeDatabaseExtensions.IsPointerType(null));
    }

    #endregion
}
