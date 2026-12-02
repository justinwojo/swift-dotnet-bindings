// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Diagnostics.CodeAnalysis;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for MarshallingHelpers utility methods.
/// </summary>
public class MarshallingHelpersTests
{
    [Fact]
    public void MethodIsSetter_RequiresTheCaseSensitiveSuffix()
    {
        foreach (var name in new[] { "myProperty_Set", "my_Property_Set" })
            Assert.True(MarshallingHelpers.MethodIsSetter(CreateMethodDecl(name)), $"{name} should be a setter");

        foreach (var name in new[] { "myProperty_Get", "doSomething", "resetSet", "set_something", "myProperty_set" })
            Assert.False(MarshallingHelpers.MethodIsSetter(CreateMethodDecl(name)), $"{name} should not be a setter");
    }

    [Fact]
    public void IsObjCBridged_RequiresTheBridgeFlag()
    {
        foreach (var flags in new[] { TypeRecordFlags.ObjCBridged,
                     TypeRecordFlags.ObjCBridged | TypeRecordFlags.RequiresMemoryManagement })
            Assert.True(MarshallingHelpers.IsObjCBridged(CreateTypeRecord(flags)), $"{flags} should use the ObjC bridge");

        foreach (var flags in new[] { TypeRecordFlags.None, TypeRecordFlags.Frozen, TypeRecordFlags.RequiresMemoryManagement })
            Assert.False(MarshallingHelpers.IsObjCBridged(CreateTypeRecord(flags)), $"{flags} should not use the ObjC bridge");
    }

    #region UsesHandleAccessor Tests

    // Shape C shared predicate: "does this type's C# projection expose the native pointer via a
    // bare `.Handle` accessor rather than an ISwiftObject `.Payload` SafeHandle?" It is the UNION of
    // three independent ObjC-backed facts — before the fix, two emitters each consulted only one
    // half (ProtocolProxyEmitter's proxy witness-dispatch checked ObjC-rooted only → CGContext, an
    // ObjC-bridged CFType, fell to a nonexistent `.Payload`; SwiftUIBridgeEmitter checked
    // bridged/bridgeable only → an ObjC-ROOTED RiveViewModel fell to `.Payload`). This single
    // predicate is what both now consult so a third emitter can't reintroduce the split.

    [Theory]
    [InlineData(TypeRecordFlags.ObjCRooted)]     // NSObject-subclass Swift class (e.g. RiveViewModel) — C2 face
    [InlineData(TypeRecordFlags.ObjCBridged)]    // native-remapped CFType/.NET binding (e.g. CGContext) — C1 face
    [InlineData(TypeRecordFlags.ObjCBridgeable)] // ObjC-bridgeable value type (e.g. Foundation.URL → NSUrl)
    public void UsesHandleAccessor_ReturnsTrueForEveryObjCBackedFlavor(TypeRecordFlags objcFlag)
    {
        Assert.True(MarshallingHelpers.UsesHandleAccessor(CreateTypeRecord(objcFlag)));
    }

    [Fact]
    public void UsesHandleAccessor_ReturnsTrueWhenObjCFlagCombinedWithOtherFlags()
    {
        // CGContext carries ObjCBridged | RequiresMemoryManagement; the memory-management flag
        // must not mask the ObjC-backed classification.
        var typeRecord = CreateTypeRecord(TypeRecordFlags.ObjCBridged | TypeRecordFlags.RequiresMemoryManagement);
        Assert.True(MarshallingHelpers.UsesHandleAccessor(typeRecord));
    }

    [Fact]
    public void UsesHandleAccessor_ReturnsFalseForPureSwiftClass()
    {
        // A pure Swift class (RequiresMemoryManagement, none of the ObjC flags) carries a `.Payload`
        // SafeHandle, NOT a bare `.Handle` — the predicate must NOT route it to the handle path.
        var typeRecord = CreateTypeRecord(TypeRecordFlags.RequiresMemoryManagement);
        Assert.False(MarshallingHelpers.UsesHandleAccessor(typeRecord));
    }

    [Fact]
    public void UsesHandleAccessor_ReturnsFalseForFrozenValueStruct()
    {
        var typeRecord = CreateTypeRecord(TypeRecordFlags.Frozen);
        Assert.False(MarshallingHelpers.UsesHandleAccessor(typeRecord));
    }

    #endregion

    #region MethodRequiresIndirectResult Tests

    [Fact]
    public void MethodRequiresIndirectResult_AsyncMethod_ReturnsFalse()
    {
        // Async methods never need indirect result
        var env = CreateMethodEnv(returnType: new NamedTypeSpec("Swift.Int"), isAsync: true);
        Assert.False(MarshallingHelpers.MethodRequiresIndirectResult(env));
    }

    [Fact]
    public void MethodRequiresIndirectResult_FailableConstructor_ReturnsTrue()
    {
        // Failable constructors (init?) always need indirect result for Optional<Self> checking
        var env = CreateMethodEnv(
            returnType: new NamedTypeSpec("Swift.Int"),
            isConstructor: true,
            isFailable: true,
            parentDecl: CreateFrozenStructParent());
        Assert.True(MarshallingHelpers.MethodRequiresIndirectResult(env));
    }

    [Fact]
    public void MethodRequiresIndirectResult_NonFrozenConstructor_ReturnsTrue()
    {
        // Non-frozen struct constructors need indirect result
        var env = CreateMethodEnv(
            returnType: new NamedTypeSpec("Swift.Int"),
            isConstructor: true,
            parentDecl: CreateNonFrozenStructParent());
        Assert.True(MarshallingHelpers.MethodRequiresIndirectResult(env));
    }

    [Fact]
    public void MethodRequiresIndirectResult_CdeclFrozenStructConstructor_ReturnsTrue()
    {
        // @_cdecl frozen struct constructors write to resultPtr, not return by value.
        // The Swift @_cdecl wrapper takes UnsafeMutableRawPointer as the first parameter.
        var env = CreateMethodEnv(
            returnType: new NamedTypeSpec("Swift.Int"),
            isConstructor: true,
            usesCdeclConstructorWrapper: true,
            parentDecl: CreateFrozenStructParent());
        Assert.True(MarshallingHelpers.MethodRequiresIndirectResult(env));

        // The Swift-convention initializer can return this frozen value in registers.
        var swift = CreateMethodEnv(new NamedTypeSpec("Swift.Int"), isConstructor: true,
            parentDecl: CreateFrozenStructParent());
        Assert.False(MarshallingHelpers.MethodRequiresIndirectResult(swift), "Swift-convention frozen initializer returns directly");
    }

    [Fact]
    public void MethodRequiresIndirectResult_CdeclClassConstructor_ReturnsFalse()
    {
        // @_cdecl class constructors return a pointer directly, not via resultPtr.
        var env = CreateMethodEnv(
            returnType: new NamedTypeSpec("TestModule.MyClass"),
            isConstructor: true,
            usesCdeclConstructorWrapper: true,
            parentDecl: CreateClassParent());
        Assert.False(MarshallingHelpers.MethodRequiresIndirectResult(env));

        // Both routes return the retained class reference in a register.
        var swift = CreateMethodEnv(new NamedTypeSpec("TestModule.MyClass"), isConstructor: true,
            parentDecl: CreateClassParent());
        Assert.False(MarshallingHelpers.MethodRequiresIndirectResult(swift), "Swift-convention class initializer returns directly");
    }

    [Fact]
    public void MethodRequiresIndirectResult_ClosureReturn_ReturnsFalse()
    {
        // Closure return types are passed as function pointers, not indirectly
        var closureReturn = new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty);
        var env = CreateMethodEnv(returnType: closureReturn);
        Assert.False(MarshallingHelpers.MethodRequiresIndirectResult(env));
    }

    [Fact]
    public void MethodRequiresIndirectResult_BareAnyReturnOnADirectSwiftCall_ReturnsTrue()
    {
        // Swift returns the opaque existential (`Any`) through the indirect-result register,
        // although its four-word container would fit the managed convention's registers.
        var env = CreateMethodEnv(returnType: new ProtocolListTypeSpec());
        Assert.True(MarshallingHelpers.MethodRequiresIndirectResult(env));
    }

    [Fact]
    public void MethodRequiresIndirectResult_TupleWithGenericElements_ReturnsTrue()
    {
        // Tuples with generic type parameter elements require indirect result
        var tupleReturn = new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("τ_0_0"),
            new NamedTypeSpec("Swift.Int")
        });
        var env = CreateMethodEnv(returnType: tupleReturn);
        Assert.True(MarshallingHelpers.MethodRequiresIndirectResult(env));
    }

    [Fact]
    public void MethodRequiresIndirectResult_GenericReturn_ReturnsTrue()
    {
        // Generic return types need indirect result because sizes are unknown
        var env = CreateMethodEnv(returnType: new NamedTypeSpec("Swift.Int"), isGenericReturn: true);
        Assert.True(MarshallingHelpers.MethodRequiresIndirectResult(env));
    }

    [Fact]
    public void MethodRequiresIndirectResult_ClassReturn_ReturnsFalse()
    {
        // Swift classes return pointers directly in registers
        var env = CreateMethodEnv(returnType: new NamedTypeSpec("TestModule.MyClass"));
        Assert.False(MarshallingHelpers.MethodRequiresIndirectResult(env));
    }

    [Fact]
    public void MethodRequiresIndirectResult_FrozenStructReturn_ReturnsFalse()
    {
        // Frozen structs fit in registers
        var env = CreateMethodEnv(returnType: new NamedTypeSpec("Swift.Int"));
        Assert.False(MarshallingHelpers.MethodRequiresIndirectResult(env));
    }

    [Fact]
    public void MethodRequiresIndirectResult_NonFrozenStructReturn_ReturnsTrue()
    {
        // Non-frozen types need indirect result
        var env = CreateMethodEnv(returnType: new NamedTypeSpec("TestModule.NonFrozen"));
        Assert.True(MarshallingHelpers.MethodRequiresIndirectResult(env));
    }

    [Fact]
    public void MethodRequiresIndirectResult_CdeclDynamicSelfReturn_ReturnsFalse()
    {
        // @_cdecl wrapper returns DynamicSelf as retained class pointer (UnsafeMutableRawPointer).
        // P/Invoke receives IntPtr directly — NOT indirect result.
        var selfReturn = new NamedTypeSpec("Self");
        var env = CreateMethodEnv(returnType: selfReturn);
        env.MethodDecl.UsesCdeclMethodWrapper = true;
        Assert.False(MarshallingHelpers.MethodRequiresIndirectResult(env));

        // With no class parent and no Cdecl wrapper, Dynamic Self has an unknown layout.
        Assert.True(selfReturn.IsDynamicSelf);
        env.MethodDecl.UsesCdeclMethodWrapper = false;
        Assert.True(MarshallingHelpers.MethodRequiresIndirectResult(env), "Swift-convention Self with no class parent is indirect");
    }

    [Fact]
    public void MethodRequiresIndirectResult_CdeclNonGenericTupleReturn_ReturnsTrue()
    {
        // @_cdecl wrapper writes tuple to resultPtr buffer — tuples aren't C-representable.
        // Non-@_cdecl path returns false (handled by TupleHandler), but @_cdecl needs indirect result.
        var tupleReturn = new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("Swift.Int"),
            new NamedTypeSpec("Swift.Bool")
        });
        var env = CreateMethodEnv(returnType: tupleReturn);
        env.MethodDecl.UsesCdeclMethodWrapper = true;
        Assert.True(MarshallingHelpers.MethodRequiresIndirectResult(env));

        env.MethodDecl.UsesCdeclMethodWrapper = false;
        Assert.False(MarshallingHelpers.MethodRequiresIndirectResult(env), "Swift-convention concrete tuple uses the tuple route");
        Assert.False(MarshallingHelpers.IsUnmodeledMixedGenericTupleReturn(env), "Concrete tuple does not carry generic parameters");
    }

    [Fact]
    public void MethodRequiresIndirectResult_CdeclArrayReturn_ReturnsTrue()
    {
        // @_cdecl method returning Swift.Array<T> must use indirect result.
        // Swift wrapper writes to resultPtr via initializeMemory(as:). Without this fix,
        // the P/Invoke returned IntPtr (the non-@_cdecl bound generic path), causing
        // a signature mismatch with the void+resultPtr Swift wrapper.
        var arrayReturn = new NamedTypeSpec("Swift.Array");
        arrayReturn.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        var env = CreateMethodEnv(returnType: arrayReturn);
        env.MethodDecl.UsesCdeclMethodWrapper = true;
        Assert.True(MarshallingHelpers.MethodRequiresIndirectResult(env));

        env.MethodDecl.UsesCdeclMethodWrapper = false;
        Assert.False(MarshallingHelpers.MethodRequiresIndirectResult(env), "Swift-convention array uses the bound-generic route");
    }

    [Fact]
    public void MethodRequiresIndirectResult_CdeclBoundGenericClassReturn_ReturnsFalse()
    {
        // Bound generic CLASS returns (e.g., `Mapper<T>`) use the ClassPointer convention:
        // the @_cdecl wrapper returns `Unmanaged.passRetained(... as AnyObject).toOpaque()` as
        // `UnsafeMutableRawPointer`, and the C# P/Invoke must receive IntPtr directly — NOT via
        // an indirect resultPtr buffer. CdeclReturnMapping.Classify already picks ClassPointer
        // for typeRecord.Kind == Class; IsCdeclIndirectResultRequired must agree (the two
        // emitters have to match or factory dispose crashes on swift_release of a garbage ptr).
        var classReturn = new NamedTypeSpec("TestModule.MyClass");
        classReturn.GenericParameters.Add(new NamedTypeSpec("Swift.Int"));
        var env = CreateMethodEnv(returnType: classReturn);
        env.MethodDecl.UsesCdeclMethodWrapper = true;
        Assert.False(MarshallingHelpers.MethodRequiresIndirectResult(env));
    }

    #endregion

    [Fact]
    public void IsCoreFoundationType_CategorizesFrameworkTypes()
    {
        string[] nativeObjects = [
            "CoreText.CTFont", "CoreGraphics.CGColor", "CoreImage.CIFilter",
            "CoreAnimation.CALayer", "CoreMedia.CMTime", "CoreVideo.CVPixelBuffer",
            "Security.SecKey", "CoreFoundation.CFString"
        ];
        foreach (var type in nativeObjects)
            Assert.True(MarshallingHelpers.IsCoreFoundationType(type), $"{type} should use the native-object route");

        foreach (var type in new[] { "UIKit.UIImage", "Foundation.NSObject", "AppKit.NSView" })
            Assert.False(MarshallingHelpers.IsCoreFoundationType(type), $"{type} should use the NSObject route");
    }

    [Fact]
    public void FormatObjCBridgeCall_BorrowedNSObject_UsesGetNSObject()
    {
        Assert.Equal("ObjCRuntime.Runtime.GetNSObject<UIKit.UIImage>(result)!",
            MarshallingHelpers.FormatObjCBridgeCall("UIKit.UIImage", "result", nonNull: true));
        Assert.Equal("ObjCRuntime.Runtime.GetNSObject<Foundation.NSData>(result)",
            MarshallingHelpers.FormatObjCBridgeCall("Foundation.NSData", "result"));
    }

    [Fact]
    public void FormatObjCBridgeCall_CoreFoundation_UsesGetINativeObjectWithOwnership()
    {
        Assert.Equal("ObjCRuntime.Runtime.GetINativeObject<CoreText.CTFont>(result, false)",
            MarshallingHelpers.FormatObjCBridgeCall("CoreText.CTFont", "result", nonNull: false));
        Assert.Equal("ObjCRuntime.Runtime.GetINativeObject<CoreGraphics.CGColor>(ptr, false)!",
            MarshallingHelpers.FormatObjCBridgeCall("CoreGraphics.CGColor", "ptr", nonNull: true));
        Assert.Equal("ObjCRuntime.Runtime.GetINativeObject<CoreText.CTFont>(result, true)",
            MarshallingHelpers.FormatObjCBridgeCall("CoreText.CTFont", "result", ownsReference: true));
    }

    [Fact]
    public void FormatObjCBridgeCall_NSObjectType_OwnsReference_UsesGetINativeObject()
    {
        // GetINativeObject adopts the +1 reference without an extra retain.
        Assert.Equal("ObjCRuntime.Runtime.GetINativeObject<UIKit.UIImage>(ptr, true)",
            MarshallingHelpers.FormatObjCBridgeCall("UIKit.UIImage", "ptr", ownsReference: true));
        Assert.Equal("ObjCRuntime.Runtime.GetINativeObject<Foundation.NSData>(ptr, true)!",
            MarshallingHelpers.FormatObjCBridgeCall("Foundation.NSData", "ptr", nonNull: true, ownsReference: true));
    }

    #region IsOptionalObjCBridged — System Framework Fallback Tests

    [Fact]
    public void IsOptionalObjCBridged_SystemFrameworkObjCClass_ReturnsTrueViaAppleModuleFallback()
    {
        // QuartzCore.CALayer is not in the mock TypeDatabase, but the Apple module fallback
        // matches: IsKnownAppleModule("QuartzCore") + HasObjCClassPrefix("QuartzCore.CALayer").
        var typeSpec = TypeSpecParser.Parse("Swift.Optional<QuartzCore.CALayer>");
        var db = new MockTypeDatabase();
        Assert.True(MarshallingHelpers.IsOptionalObjCBridged(typeSpec, db));
    }

    [Fact]
    public void IsOptionalObjCBridged_ObjCBridgedInDatabase_ReturnsTrue()
    {
        // Type IS in the database with ObjCBridged flag — existing behavior still works.
        var typeSpec = TypeSpecParser.Parse("Swift.Optional<UIKit.UIImage>");
        var db = new MockTypeDatabaseWithObjC();
        Assert.True(MarshallingHelpers.IsOptionalObjCBridged(typeSpec, db));
    }

    [Fact]
    public void IsOptionalObjCBridged_ObjCRootedInDatabase_ReturnsFalse()
    {
        // ObjCRooted types use SwiftOptional<T> marshalling (NOT IntPtr nullable pointer ABI).
        // PropertyHandler's GetOptionalAccessorSetterConversion dispatches ObjCRootedClassProjection
        // to SwiftOptional<T>.NewSome, not IntPtr. IsOptionalObjCBridged must NOT return true.
        var typeSpec = TypeSpecParser.Parse("Swift.Optional<TestModule.ObjCRooted>");
        var db = new MockTypeDatabaseWithObjC();
        Assert.False(MarshallingHelpers.IsOptionalObjCBridged(typeSpec, db));
    }

    [Fact]
    public void IsOptionalObjCBridged_NonObjCType_ReturnsFalse()
    {
        // Non-ObjC type in the database — returns false.
        var typeSpec = TypeSpecParser.Parse("Swift.Optional<TestModule.NonFrozen>");
        var db = new MockTypeDatabase();
        Assert.False(MarshallingHelpers.IsOptionalObjCBridged(typeSpec, db));
    }

    [Fact]
    public void IsOptionalObjCBridged_UIKitObjCClass_ReturnsTrueViaFallback()
    {
        // CQ-7: UIKit.UIFont is not in the mock TypeDatabase, but the Apple module fallback
        // now matches: IsKnownAppleModule("UIKit") + HasObjCClassPrefix("UIKit.UIFont").
        var typeSpec = TypeSpecParser.Parse("Swift.Optional<UIKit.UIFont>");
        var db = new MockTypeDatabase();
        Assert.True(MarshallingHelpers.IsOptionalObjCBridged(typeSpec, db));
    }

    [Fact]
    public void IsOptionalObjCBridged_NestedUIKitType_ReturnsFalse()
    {
        // Nested types like UIControl.State are structs/enums — the IsNestedType guard
        // prevents the Apple module fallback from misidentifying them as ObjC classes.
        var typeSpec = TypeSpecParser.Parse("Swift.Optional<UIKit.UIControl.State>");
        var db = new MockTypeDatabase();
        Assert.False(MarshallingHelpers.IsOptionalObjCBridged(typeSpec, db));
    }

    [Fact]
    public void IsOptionalObjCBridged_CoreMotionValueStruct_ReturnsFalse()
    {
        // CoreMotion is an OptionalFallback module with objcPrefix "CM", but CMAcceleration
        // is a genuine C value struct registered in valueTypes. The IsKnownAppleValueType
        // guard must veto the weak ObjC-class fallback so Optional<CMAcceleration> is NOT
        // marshalled as ObjCBridged (which would emit GetINativeObject<CMAcceleration>/.Handle —
        // CS0315/CS1061, the RealityFoundation regression).
        var typeSpec = TypeSpecParser.Parse("Swift.Optional<CoreMotion.CMAcceleration>");
        var db = new MockTypeDatabase();
        Assert.False(MarshallingHelpers.IsOptionalObjCBridged(typeSpec, db));
    }

    /// <summary>Mock database with ObjC type records for IsOptionalObjCBridged tests.</summary>
    private class MockTypeDatabaseWithObjC : ITypeDatabase
    {
        private readonly Dictionary<string, TypeRecord> _types = new()
        {
            ["UIKit.UIImage"] = new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("UIKit", "UIImage"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("UIKit.UIImage"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.ObjCBridged | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            },
            ["TestModule.ObjCRooted"] = new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "ObjCRooted"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.ObjCRooted"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.ObjCRooted | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            }
        };

        public string? AsyncLibraryName => null;
        public bool IsTypeProcessed(SwiftTypeName s) => _types.ContainsKey(s.ModuleQualifiedName);
        public bool TryGetTypeRecord(SwiftTypeName s, [NotNullWhen(true)] out TypeRecord? r) => _types.TryGetValue(s.ModuleQualifiedName, out r);
        public string GetLibraryPath(string m) => "";
        public void UpdateTypeRecord(SwiftTypeName n, TypeRecord r) { }
    }

    #endregion

    [Fact]
    public void MapQualifiedTypeToNet_UsesTheRegistryAndPreservesUnmappedNames()
    {
        Assert.Equal("CoreAnimation", MarshallingHelpers.MapSwiftModuleToNetNamespace("QuartzCore"));
        Assert.Equal("CoreAnimation.CALayer", MarshallingHelpers.MapQualifiedTypeToNet("QuartzCore.CALayer"));
        Assert.Equal("UIKit.UIView", MarshallingHelpers.MapQualifiedTypeToNet("UIKit.UIView"));
    }

    #region IsUnmodeledMixedGenericTupleReturn Tests

    private static TupleTypeSpec Tuple(params TypeSpec[] elements) =>
        new TupleTypeSpec(elements.ToList());

    private static NamedTypeSpec BoundGeneric(string baseName, params TypeSpec[] args)
    {
        var spec = new NamedTypeSpec(baseName);
        foreach (var arg in args)
            spec.GenericParameters.Add(arg);
        return spec;
    }

    public static TheoryData<TupleTypeSpec> MixedGenericTupleShapes() => new()
    {
        // (T, Int): trailing loadable element returns direct while T is @out
        Tuple(new NamedTypeSpec("τ_0_0"), new NamedTypeSpec("Swift.Int")),
        // (Int, T): element order must not matter
        Tuple(new NamedTypeSpec("Swift.Int"), new NamedTypeSpec("τ_0_0")),
        // (Array<T>, T): bound generic returns direct as a single reference
        Tuple(BoundGeneric("Swift.Array", new NamedTypeSpec("τ_0_0")), new NamedTypeSpec("τ_0_0")),
        // (T, Optional<T>): both address-only but not uniformly bare
        Tuple(new NamedTypeSpec("τ_0_0"), BoundGeneric("Swift.Optional", new NamedTypeSpec("τ_0_0"))),
        // (T, Array<T>, Int): three-element mix with two direct results
        Tuple(new NamedTypeSpec("τ_0_0"), BoundGeneric("Swift.Array", new NamedTypeSpec("τ_0_0")), new NamedTypeSpec("Swift.Int")),
        // (Array<T>, Array<T>): generic-containing but fully loadable — still not the modeled all-bare shape
        Tuple(BoundGeneric("Swift.Array", new NamedTypeSpec("τ_0_0")), BoundGeneric("Swift.Array", new NamedTypeSpec("τ_0_0"))),
    };

    [Theory]
    [MemberData(nameof(MixedGenericTupleShapes))]
    public void IsUnmodeledMixedGenericTupleReturn_MixedShapes_ReturnsTrue(TupleTypeSpec tupleReturn)
    {
        var env = CreateMethodEnv(returnType: tupleReturn);
        Assert.True(MarshallingHelpers.IsUnmodeledMixedGenericTupleReturn(env));
        // The mixed shape must never overlap the modeled uniform multi-@out branch.
        Assert.False(MarshallingHelpers.IsMultiElementGenericTupleIndirectReturn(env));
    }

    [Fact]
    public void IsUnmodeledMixedGenericTupleReturn_AllBareTuple_ReturnsFalse()
    {
        // (T, U) is the modeled uniform multi-@out shape — must stay emitted.
        var env = CreateMethodEnv(returnType: Tuple(new NamedTypeSpec("τ_0_0"), new NamedTypeSpec("τ_0_1")));
        Assert.False(MarshallingHelpers.IsUnmodeledMixedGenericTupleReturn(env));
        Assert.True(MarshallingHelpers.IsMultiElementGenericTupleIndirectReturn(env));
    }

    [Fact]
    public void IsUnmodeledMixedGenericTupleReturn_SingleElementTuple_ReturnsFalse()
    {
        // Swift collapses a single-element tuple to its bare element type.
        var env = CreateMethodEnv(returnType: Tuple(new NamedTypeSpec("τ_0_0")));
        Assert.False(MarshallingHelpers.IsUnmodeledMixedGenericTupleReturn(env));
    }

    [Fact]
    public void IsUnmodeledMixedGenericTupleReturn_AsyncMethod_ReturnsFalse()
    {
        // Async methods flatten results through a callback — no direct-symbol tuple return.
        var env = CreateMethodEnv(
            returnType: Tuple(new NamedTypeSpec("τ_0_0"), new NamedTypeSpec("Swift.Int")),
            isAsync: true);
        Assert.False(MarshallingHelpers.IsUnmodeledMixedGenericTupleReturn(env));
    }

    [Fact]
    public void IsUnmodeledMixedGenericTupleReturn_CdeclMethodWrapper_ReturnsFalse()
    {
        // @_cdecl wrappers marshal the tuple through a wrapper-owned buffer — safe path.
        var env = CreateMethodEnv(returnType: Tuple(new NamedTypeSpec("τ_0_0"), new NamedTypeSpec("Swift.Int")));
        env.MethodDecl.UsesCdeclMethodWrapper = true;
        Assert.False(MarshallingHelpers.IsUnmodeledMixedGenericTupleReturn(env));
    }

    [Fact]
    public void IsUnmodeledMixedGenericTupleReturn_WrapperLibrary_ReturnsFalse()
    {
        // Wrapper-library shapes declare their own explicit lowering.
        var env = CreateMethodEnv(returnType: Tuple(new NamedTypeSpec("τ_0_0"), new NamedTypeSpec("Swift.Int")));
        env.MethodDecl.UsesWrapperLibrary = true;
        Assert.False(MarshallingHelpers.IsUnmodeledMixedGenericTupleReturn(env));
    }

    [Fact]
    public void IsUnmodeledMixedGenericTupleReturn_NonTupleReturn_ReturnsFalse()
    {
        var env = CreateMethodEnv(returnType: new NamedTypeSpec("τ_0_0"), isGenericReturn: true);
        Assert.False(MarshallingHelpers.IsUnmodeledMixedGenericTupleReturn(env));
    }

    #endregion

    #region IsUnmodeledAddressOnlyTupleReturn Tests

    private static NamedTypeSpec Existential(string protocol) => new(protocol) { IsAny = true };

    /// <summary>
    /// Swift returns each address-only element of a tuple through its own leading indirect-result
    /// argument (IR: <c>(R, Int32)</c> lowers to <c>i32 f(ptr %out0, …)</c>, <c>(any P, Int)</c> to
    /// <c>i64 f(ptr %out0, …)</c>), and a direct import returning the tuple as a ValueTuple passes
    /// no such argument. Each shape here must be refused on the direct path.
    /// </summary>
    public static TheoryData<TupleTypeSpec> AddressOnlyTupleShapes() => new()
    {
        // A resilient struct beside a loadable element.
        Tuple(new NamedTypeSpec("TestModule.NonFrozen"), new NamedTypeSpec("Swift.Int")),
        // Element order must not matter.
        Tuple(new NamedTypeSpec("Swift.Int"), new NamedTypeSpec("TestModule.NonFrozen")),
        // An opaque existential.
        Tuple(Existential("TestModule.Tagged"), new NamedTypeSpec("Swift.Int")),
        // A bare Any.
        Tuple(new ProtocolListTypeSpec(), new NamedTypeSpec("Swift.Int")),
        // A loadable class reference before an Any.
        Tuple(new ProtocolListTypeSpec(), new NamedTypeSpec("TestModule.MyClass")),
        // A composition with a protocol only the type database knows (any Tagged & Sendable).
        Tuple(
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.Tagged"), new NamedTypeSpec("Swift.Sendable") }),
            new NamedTypeSpec("Swift.Int32")),
    };

    [Theory]
    [MemberData(nameof(AddressOnlyTupleShapes))]
    public void IsUnmodeledAddressOnlyTupleReturn_AddressOnlyElement_ReturnsTrue(TupleTypeSpec tupleReturn)
    {
        var env = CreateMethodEnv(returnType: tupleReturn);
        Assert.True(MarshallingHelpers.IsUnmodeledAddressOnlyTupleReturn(env, out var offending));
        Assert.False(string.IsNullOrEmpty(offending));
    }

    public static TheoryData<TupleTypeSpec> LoadableTupleShapes() => new()
    {
        Tuple(new NamedTypeSpec("Swift.Int"), new NamedTypeSpec("Swift.Bool")),
        Tuple(new NamedTypeSpec("Swift.String"), new NamedTypeSpec("Swift.Int")),
        Tuple(new NamedTypeSpec("TestModule.MyClass"), new NamedTypeSpec("Swift.Int")),
        // A class-bound existential is a reference and its witness table, returned direct.
        Tuple(Existential("TestModule.ClassTagged"), new NamedTypeSpec("Swift.Int")),
    };

    [Theory]
    [MemberData(nameof(LoadableTupleShapes))]
    public void IsUnmodeledAddressOnlyTupleReturn_LoadableElements_ReturnsFalse(TupleTypeSpec tupleReturn)
    {
        var env = CreateMethodEnv(returnType: tupleReturn);
        Assert.False(MarshallingHelpers.IsUnmodeledAddressOnlyTupleReturn(env, out _));
    }

    [Fact]
    public void IsUnmodeledAddressOnlyTupleReturn_ModeledRoutes_ReturnFalse()
    {
        var shape = Tuple(new NamedTypeSpec("TestModule.NonFrozen"), new NamedTypeSpec("Swift.Int"));

        // The @_cdecl wrapper writes the tuple into a buffer it owns.
        var cdecl = CreateMethodEnv(returnType: shape);
        cdecl.MethodDecl.UsesCdeclMethodWrapper = true;
        Assert.False(MarshallingHelpers.IsUnmodeledAddressOnlyTupleReturn(cdecl, out _));

        // Async results flatten through the callback.
        Assert.False(MarshallingHelpers.IsUnmodeledAddressOnlyTupleReturn(CreateMethodEnv(returnType: shape, isAsync: true), out _));

        // The uniform all-bare generic tuple keeps its multi-@out branch.
        var allBare = CreateMethodEnv(returnType: Tuple(new NamedTypeSpec("τ_0_0"), new NamedTypeSpec("τ_0_1")));
        Assert.False(MarshallingHelpers.IsUnmodeledAddressOnlyTupleReturn(allBare, out _));
    }

    #endregion

    #region Helper Methods

    private static MethodDecl CreateMethodDecl(string name)
    {
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s{name}",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    Name = string.Empty,
                    PrivateName = string.Empty,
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
            IsSynthesizedAccessor = true
        };
    }

    private static TypeRecord CreateTypeRecord(TypeRecordFlags flags)
    {
        return new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Test", "TestType"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Test.TestType"),
            MetadataAccessor = "testAccessor",
            Flags = flags,
            Kind = TypeRecordKind.Class
        };
    }

    private static ModuleDecl CreateModuleDecl()
    {
        return new ModuleDecl
        {
            Name = "TestModule",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    private static StructDecl CreateFrozenStructParent()
    {
        var moduleDecl = CreateModuleDecl();
        return new StructDecl
        {
            Name = "TestStruct",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.TestStruct"),
            MangledName = "$sN",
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
            MetadataAccessor = "$sMa"
        };
    }

    private static StructDecl CreateNonFrozenStructParent()
    {
        var moduleDecl = CreateModuleDecl();
        return new StructDecl
        {
            Name = "NonFrozenStruct",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.NonFrozenStruct"),
            MangledName = "$sN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = CreateModuleDecl(),
            ModuleDecl = CreateModuleDecl(),
            IsFrozen = false,
            MetadataAccessor = "$sMa"
        };
    }

    private static ClassDecl CreateClassParent()
    {
        var moduleDecl = CreateModuleDecl();
        return new ClassDecl
        {
            Name = "TestClass",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.TestClass"),
            MangledName = "$sN",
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
    }

    private static MethodEnvironment CreateMethodEnv(
        TypeSpec returnType,
        bool isAsync = false,
        bool isConstructor = false,
        bool isFailable = false,
        bool isGenericReturn = false,
        bool usesCdeclConstructorWrapper = false,
        BaseDecl? parentDecl = null)
    {
        var moduleDecl = CreateModuleDecl();
        parentDecl ??= moduleDecl;

        var method = new MethodDecl
        {
            Name = isConstructor ? "init" : "testMethod",
            MangledName = "$sTest",
            MethodType = MethodType.Instance,
            IsConstructor = isConstructor,
            IsFailable = isFailable,
            UsesCdeclConstructorWrapper = usesCdeclConstructorWrapper,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = returnType,
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = isGenericReturn,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = isAsync,
            IsSynthesizedAccessor = false
        };

        return new MethodEnvironment(method, new MockTypeDatabase());
    }

    #endregion

    #region MockTypeDatabase

    private class MockTypeDatabase : ITypeDatabase
    {
        private readonly Dictionary<string, TypeRecord> _types;

        public string? AsyncLibraryName => null;

        public MockTypeDatabase()
        {
            _types = new Dictionary<string, TypeRecord>
            {
                ["Swift.Int"] = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.NIntType,
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                    MetadataAccessor = "",
                    Flags = TypeRecordFlags.Frozen,
                    Kind = TypeRecordKind.Struct
                },
                ["Swift.Bool"] = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Boolean"),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Bool"),
                    MetadataAccessor = "",
                    Flags = TypeRecordFlags.Frozen,
                    Kind = TypeRecordKind.Struct
                },
                ["Swift.String"] = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftString"),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                    MetadataAccessor = "",
                    Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Struct
                },
                ["Swift.Array"] = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftArray"),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Array"),
                    MetadataAccessor = "",
                    Flags = TypeRecordFlags.Frozen,
                    Kind = TypeRecordKind.Struct
                },
                ["Swift.Optional"] = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftOptional"),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Optional"),
                    MetadataAccessor = "",
                    Flags = TypeRecordFlags.Frozen,
                    Kind = TypeRecordKind.Struct
                },
                ["TestModule.MyClass"] = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "MyClass"),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.MyClass"),
                    MetadataAccessor = "",
                    Flags = TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Class
                },
                ["TestModule.NonFrozen"] = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "NonFrozen"),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.NonFrozen"),
                    MetadataAccessor = "",
                    Flags = TypeRecordFlags.None,
                    Kind = TypeRecordKind.Struct
                },
                ["TestModule.Tagged"] = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "ITagged"),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Tagged"),
                    MetadataAccessor = "",
                    Flags = TypeRecordFlags.None,
                    Kind = TypeRecordKind.Protocol
                },
                ["Swift.Sendable"] = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "ISendable"),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Sendable"),
                    MetadataAccessor = "",
                    Flags = TypeRecordFlags.None,
                    Kind = TypeRecordKind.Protocol
                },
                ["TestModule.ClassTagged"] = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "IClassTagged"),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.ClassTagged"),
                    MetadataAccessor = "",
                    Flags = TypeRecordFlags.ClassBound,
                    Kind = TypeRecordKind.Protocol
                }
            };
        }

        public bool IsTypeProcessed(SwiftTypeName swiftTypeName) =>
            _types.ContainsKey(swiftTypeName.ModuleQualifiedName);

        public bool TryGetTypeRecord(SwiftTypeName swiftTypeName, [NotNullWhen(returnValue: true)] out TypeRecord? record)
        {
            return _types.TryGetValue(swiftTypeName.ModuleQualifiedName, out record);
        }

        public string GetLibraryPath(string moduleName) => "";

        public void UpdateTypeRecord(SwiftTypeName name, TypeRecord record) { }
    }

    #endregion

    #region MapModulesInString Tests (CQ-1)

    [Theory]
    [InlineData("QuartzCore.CALayerContentsGravity", "CoreAnimation.CALayerContentsGravity")]
    [InlineData("ObjectiveC.NSObject", "Foundation.NSObject")]
    [InlineData("Dispatch.DispatchQueue", "CoreFoundation.DispatchQueue")]
    [InlineData("AVFAudio.AVAudioPlayer", "AVFoundation.AVAudioPlayer")]
    public void MapModulesInString_MapsKnownModules(string input, string expected)
    {
        Assert.Equal(expected, MarshallingHelpers.MapModulesInString(input));
    }

    [Theory]
    [InlineData("UIKit.UIImage")]
    [InlineData("Swift.Int")]
    [InlineData("NoModule")]
    [InlineData("")]
    public void MapModulesInString_LeavesUnmappedModulesUnchanged(string input)
    {
        Assert.Equal(input, MarshallingHelpers.MapModulesInString(input));
    }

    [Fact]
    public void MapModulesInString_MapsModulesInDiagnosticString()
    {
        var input = "return type 'QuartzCore.CALayerContentsGravity' is not dispatchable";
        var expected = "return type 'CoreAnimation.CALayerContentsGravity' is not dispatchable";
        Assert.Equal(expected, MarshallingHelpers.MapModulesInString(input));
    }

    #endregion

    #region UnsafeRawBufferPointer / UnsafeMutableRawBufferPointer Predicates

    [Fact]
    public void IsUnsafeRawBufferPointer_ReadOnlyVariant_ReturnsTrue()
    {
        var spec = new NamedTypeSpec("Swift.UnsafeRawBufferPointer");
        Assert.True(MarshallingHelpers.IsUnsafeRawBufferPointer(spec));
        Assert.False(MarshallingHelpers.IsUnsafeMutableRawBufferPointer(spec));
        Assert.True(MarshallingHelpers.IsAnyUnsafeRawBufferPointer(spec));
    }

    [Fact]
    public void IsUnsafeMutableRawBufferPointer_MutableVariant_ReturnsTrue()
    {
        var spec = new NamedTypeSpec("Swift.UnsafeMutableRawBufferPointer");
        Assert.False(MarshallingHelpers.IsUnsafeRawBufferPointer(spec));
        Assert.True(MarshallingHelpers.IsUnsafeMutableRawBufferPointer(spec));
        Assert.True(MarshallingHelpers.IsAnyUnsafeRawBufferPointer(spec));
    }

    [Theory]
    [InlineData("Swift.UnsafePointer")]
    [InlineData("Swift.UnsafeMutablePointer")]
    [InlineData("Swift.UnsafeRawPointer")]
    [InlineData("Swift.UnsafeMutableRawPointer")]
    [InlineData("Swift.UnsafeBufferPointer")]
    [InlineData("Swift.UnsafeMutableBufferPointer")]
    [InlineData("Swift.Int")]
    [InlineData("Swift.String")]
    public void RawBufferPointerPredicates_OtherPointerTypes_ReturnFalse(string typeName)
    {
        // Bare pointers and typed buffer pointers are explicitly NOT raw buffer pointers.
        // Bare UnsafeMutableRawPointer in particular has no length and cannot project to
        // Span<byte> — bare pointers lack a length component and do not split to (ptr, len).
        var spec = new NamedTypeSpec(typeName);
        Assert.False(MarshallingHelpers.IsUnsafeRawBufferPointer(spec));
        Assert.False(MarshallingHelpers.IsUnsafeMutableRawBufferPointer(spec));
        Assert.False(MarshallingHelpers.IsAnyUnsafeRawBufferPointer(spec));
    }

    [Fact]
    public void RawBufferPointerPredicates_NullSpec_ReturnsFalse()
    {
        Assert.False(MarshallingHelpers.IsUnsafeRawBufferPointer(null));
        Assert.False(MarshallingHelpers.IsUnsafeMutableRawBufferPointer(null));
        Assert.False(MarshallingHelpers.IsAnyUnsafeRawBufferPointer(null));
    }

    #endregion

    #region IsSwiftResult Tests

    [Fact]
    public void IsSwiftResult_BoundResult_ReturnsTrue()
    {
        // Swift.Result<LoadedAsset, any Error> — the matcher keys on the module-qualified
        // name, independent of the (success, failure) generic arguments.
        var result = new NamedTypeSpec("Swift.Result");
        result.GenericParameters.Add(new NamedTypeSpec("TestModule.LoadedAsset"));
        result.GenericParameters.Add(new ProtocolListTypeSpec(new[] { new NamedTypeSpec("Swift.Error") }));

        Assert.True(MarshallingHelpers.IsSwiftResult(result));

        Assert.True(MarshallingHelpers.IsSwiftResult(new NamedTypeSpec("Swift.Result")), "Bare Swift.Result");
    }

    [Fact]
    public void IsSwiftResult_Optional_ReturnsFalse()
    {
        // Sibling stdlib generic — must not be mistaken for Result.
        Assert.False(MarshallingHelpers.IsSwiftResult(new NamedTypeSpec("Swift.Optional")));

        Assert.False(MarshallingHelpers.IsSwiftResult(new NamedTypeSpec("Swift.Int")), "Swift.Int is not a result");
        Assert.False(MarshallingHelpers.IsSwiftResult(null), "An absent type is not a result");
    }

    #endregion
}
