// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Diagnostics.CodeAnalysis;
using BindingsGeneration.ObjC;
using BindingsGeneration.Tests.ObjCTests;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for TypeProjectionFactory — verifies correct routing of TypeSpec
/// to the appropriate ITypeProjection, and null for unsupported types.
/// </summary>
public class TypeProjectionFactoryTests
{
    private readonly TypeProjectionFactory _factory = new();

    #region Well-Known Simple Types

    [Fact]
    public void Project_SwiftBool_ReturnsBoolProjection()
    {
        var typeSpec = new NamedTypeSpec("Swift.Bool");
        var ctx = CreateContext();

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<BoolProjection>(projection);
        Assert.Equal("bool", projection.PublicType);
        // Qualified: the attribute is emitted into `namespace <SwiftModule>`, where a bound
        // library's own `MarshalAs`/`UnmanagedType` would otherwise capture it.
        Assert.Equal(
            "[global::System.Runtime.InteropServices.MarshalAs(global::System.Runtime.InteropServices.UnmanagedType.U1)]",
            projection.PInvokeAttribute);
    }

    [Fact]
    public void Project_SwiftString_ReturnsStringProjection()
    {
        var typeSpec = new NamedTypeSpec("Swift.String");
        var ctx = CreateContext();

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<StringProjection>(projection);
        Assert.Equal("string", projection.PublicType);
        Assert.Equal("SwiftString", projection.PInvokeType);
    }

    #endregion

    #region TypeDatabase-Resolved Types

    [Fact]
    public void Project_ObjCBridgedType_ReturnsObjCBridgedProjection()
    {
        var db = new MockTypeDatabase();
        db.AddType("TestModule.BridgedType", new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "BridgedType"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.BridgedType"),
            MetadataAccessor = "",
            Flags = TypeRecordFlags.ObjCBridged,
            Kind = TypeRecordKind.Class
        });
        var ctx = CreateContext(db);
        var typeSpec = new NamedTypeSpec("TestModule.BridgedType");

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<ObjCBridgedProjection>(projection);
        Assert.Equal("TestModule.BridgedType", projection.PublicType);
    }

    [Fact]
    public void Project_ObjCBridgeableType_ReturnsObjCBridgeableProjection()
    {
        var db = new MockTypeDatabase();
        db.AddType("Foundation.URL", new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftURL"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.URL"),
            MetadataAccessor = "",
            Flags = TypeRecordFlags.RequiresMemoryManagement | TypeRecordFlags.ObjCBridgeable,
            Kind = TypeRecordKind.Struct,
            NativeTypeName = CSharpTypeName.FromNamespaceAndName("Foundation", "NSUrl")
        });
        var ctx = CreateContext(db);
        var typeSpec = new NamedTypeSpec("Foundation.URL");

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<ObjCBridgeableProjection>(projection);
        Assert.Equal("Foundation.NSUrl", projection.PublicType);
        Assert.Equal("IntPtr", projection.PInvokeType);
    }

    [Fact]
    public void Project_ObjCBridgeable_TakesPriorityOverNativeRemapped()
    {
        // ObjCBridgeable flag should win over NativeTypeName → NativeRemappedProjection dispatch
        var db = new MockTypeDatabase();
        db.AddType("Foundation.URL", new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftURL"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.URL"),
            MetadataAccessor = "",
            Flags = TypeRecordFlags.RequiresMemoryManagement | TypeRecordFlags.ObjCBridgeable,
            Kind = TypeRecordKind.Struct,
            NativeTypeName = CSharpTypeName.FromNamespaceAndName("Foundation", "NSUrl")
        });
        var ctx = CreateContext(db);
        var typeSpec = new NamedTypeSpec("Foundation.URL");

        var projection = _factory.Project(typeSpec, ctx);

        // Must NOT be NativeRemappedProjection (SafeHandle) — must be ObjCBridgeableProjection (IntPtr)
        Assert.IsNotType<NativeRemappedProjection>(projection);
        Assert.IsType<ObjCBridgeableProjection>(projection);
    }

    [Fact]
    public void Project_ObjCTypedEnumRecord_FromBridgeFactory_ReturnsObjCBridgeableProjection()
    {
        // End-to-end parity: the record ObjCBridgeRecordFactory synthesizes for an NS_TYPED_ENUM
        // (typedef NSString *FBSDKLoginAuthType NS_TYPED_EXTENSIBLE_ENUM) must route through the SAME
        // whole-object / whole-container ObjC bridge as Foundation.URL — ObjCBridgeableProjection —
        // when TypeProjectionFactory resolves a Swift member that names it. Feeding the factory's own
        // output (not a hand-built record) keeps the two ends from silently drifting apart.
        var module = ObjCModuleBuilder.Create("FBSDKLoginKit")
            .WithTypedef(new ObjCTypedefDecl
            {
                Name = "FBSDKLoginAuthType",
                UnderlyingType = new ObjCTypeRef { Name = "NSString", IsPointer = true },
                IsSwiftNewType = true,
            })
            .Build();
        var bridgeRecord = Assert.Single(
            ObjCBridgeRecordFactory.CreateRecords(module, "FBSDKLoginKit", "FacebookLogin.Binding", NullLogger.Instance));

        var db = new MockTypeDatabase();
        db.AddType(bridgeRecord.SwiftTypeName.ModuleQualifiedName, bridgeRecord);
        var ctx = CreateContext(db);
        var typeSpec = new NamedTypeSpec(bridgeRecord.SwiftTypeName.ModuleQualifiedName);

        var projection = _factory.Project(typeSpec, ctx);

        var bridgeable = Assert.IsType<ObjCBridgeableProjection>(projection);
        Assert.Equal("Foundation.NSString", bridgeable.PublicType);
        Assert.Equal("IntPtr", bridgeable.PInvokeType);
        // The whole-container bridge (NSArray/NSSet/NSDictionary) — the property that makes
        // Set<LoginAuthType> safe, unlike a plain ObjCBridged element (SwiftSet<IntPtr>).
        Assert.True(bridgeable.UsesObjCContainerBridge);
    }

    [Fact]
    public void Project_SimpleEnum_ReturnsSimpleEnumProjection()
    {
        var db = new MockTypeDatabase();
        db.AddType("TestModule.Direction", new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Direction"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Direction"),
            MetadataAccessor = "",
            Flags = TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum,
            Kind = TypeRecordKind.Enum,
            RawValueTypeName = "Int32"
        });
        var ctx = CreateContext(db);
        var typeSpec = new NamedTypeSpec("TestModule.Direction");

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<SimpleEnumProjection>(projection);
        Assert.Equal("TestModule.Direction", projection.PublicType);
        Assert.Equal("int", projection.PInvokeType);
    }

    [Fact]
    public void Project_FoundationData_ReturnsDataProjection()
    {
        // Foundation.Data → DataProjection with byte[] public type
        // Factory short-circuits before type database lookup
        var db = new MockTypeDatabase();
        var ctx = CreateContext(db);
        var typeSpec = new NamedTypeSpec("Foundation.Data");

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<DataProjection>(projection);
        Assert.Equal("byte[]", projection.PublicType);
        Assert.Equal("Swift.Foundation.Data", projection.PInvokeType);
    }

    [Fact]
    public void Project_FoundationDate_ReturnsDateProjection()
    {
        // Foundation.Date → DateProjection with DateTimeOffset public type, double P/Invoke type
        // Factory short-circuits before type database lookup
        var db = new MockTypeDatabase();
        var ctx = CreateContext(db);
        var typeSpec = new NamedTypeSpec("Foundation.Date");

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<DateProjection>(projection);
        Assert.Equal("System.DateTimeOffset", projection.PublicType);
        Assert.Equal("double", projection.PInvokeType);
    }

    [Fact]
    public void Project_FoundationLocalizedStringResource_ReturnsStringProjection()
    {
        // Foundation.LocalizedStringResource → StringProjection. The type is
        // auto-bridged by Swift but absent from the .NET Foundation assembly, so
        // it is projected to a C# string on the simple concrete wire path
        // (param rebuilt via LocalizedStringResource(stringLiteral:), return
        // resolved via String(localized:)). Factory short-circuits before the
        // type database lookup, like Foundation.Data / Foundation.Date.
        var db = new MockTypeDatabase();
        var ctx = CreateContext(db);
        var typeSpec = new NamedTypeSpec("Foundation.LocalizedStringResource");

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<StringProjection>(projection);
        Assert.Equal("string", projection.PublicType);
        Assert.Equal("SwiftString", projection.PInvokeType);
    }

    [Fact]
    public void Project_NativeRemappedNonFrozen_ReturnsNativeRemappedProjection()
    {
        // Foundation.URL → non-frozen, NativeTypeName = NSUrl, CSharpTypeName = SwiftURL
        var db = new MockTypeDatabase();
        db.AddType("Foundation.URL", new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftURL"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.URL"),
            MetadataAccessor = "",
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Struct,
            NativeTypeName = CSharpTypeName.FromNamespaceAndName("Foundation", "NSUrl")
        });
        var ctx = CreateContext(db);
        var typeSpec = new NamedTypeSpec("Foundation.URL");

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<NativeRemappedProjection>(projection);
        Assert.Equal("Foundation.NSUrl", projection.PublicType);
        Assert.Equal("SafeHandle", projection.PInvokeType);
    }

    [Fact]
    public void Project_NonFrozenStruct_ReturnsNonFrozenStructProjection()
    {
        var db = new MockTypeDatabase();
        db.AddType("TestModule.NonFrozen", new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "NonFrozen"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.NonFrozen"),
            MetadataAccessor = "",
            Flags = TypeRecordFlags.None,
            Kind = TypeRecordKind.Struct
        });
        var ctx = CreateContext(db);
        var typeSpec = new NamedTypeSpec("TestModule.NonFrozen");

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<NonFrozenStructProjection>(projection);
        Assert.Equal("TestModule.NonFrozen", projection.PublicType);
        Assert.Equal("IntPtr", projection.PInvokeType);
    }

    [Fact]
    public void Project_FrozenBlittableStruct_ReturnsBlittableProjection()
    {
        var db = new MockTypeDatabase();
        db.AddType("TestModule.Point", new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Point"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Point"),
            MetadataAccessor = "",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct
        });
        var ctx = CreateContext(db);
        var typeSpec = new NamedTypeSpec("TestModule.Point");

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<BlittableProjection>(projection);
        Assert.Equal("TestModule.Point", projection.PublicType);
        Assert.Equal("TestModule.Point", projection.PInvokeType);
    }

    [Fact]
    public void Project_Class_ReturnsClassProjection()
    {
        var db = new MockTypeDatabase();
        db.AddType("TestModule.MyClass", new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "MyClass"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.MyClass"),
            MetadataAccessor = "",
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class
        });
        var ctx = CreateContext(db);
        var typeSpec = new NamedTypeSpec("TestModule.MyClass");

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<ClassProjection>(projection);
        Assert.Equal("TestModule.MyClass", projection.PublicType);
        Assert.Equal("IntPtr", projection.PInvokeType);

        var parameterPlan = projection.GetParameterPlan("myParam");

        Assert.Equal("global::Swift.Runtime.SwiftHandleGuard.GetLiveArgumentHandle(myParam, \"myParam\")", parameterPlan.PInvokeExpression);
        Assert.Empty(parameterPlan.SetupStatements);
        Assert.Empty(parameterPlan.CleanupStatements);

        var returnPlan = projection.GetReturnPlan("result", ReturnStrategy.Direct);

        // ARC bridge: no buffer allocation, direct MarshalFromSwift
        Assert.False(returnPlan.RequiresUnsafe);
        Assert.Equal("(TestModule.MyClass)SwiftMarshal.MarshalFromSwiftObject<TestModule.MyClass>(result)", returnPlan.PInvokeExpression);
        Assert.Empty(returnPlan.SetupStatements);

        Assert.Equal("global::Swift.Runtime.SwiftHandleGuard.GetLiveHandle((global::Swift.Runtime.ISwiftObject)e)", projection.GetParameterElementConversion("e"));
        // Return element conversion is null — when used inside Optional, ToNullable() handles
        // construction via ISwiftObject.NewFromPayload. Standalone returns use GetReturnPlan.
        Assert.Null(projection.GetReturnElementConversion("e"));
    }

    #endregion

    #region ObjCBridgeableProjection

    [Fact]
    public void ObjCBridgeableProjection_ParameterPlan_ExtractsHandle()
    {
        var projection = new ObjCBridgeableProjection("Foundation.NSUrl");
        var plan = projection.GetParameterPlan("url");

        Assert.Equal("urlHandle", plan.PInvokeExpression);
        Assert.Single(plan.SetupStatements);
        var line = Assert.IsType<MarshalStatement.Line>(plan.SetupStatements[0]);
        Assert.Equal("var urlHandle = global::Swift.Runtime.SwiftHandleGuard.GetLiveObjCArgumentHandle(url, \"url\");", line.Code);

        var returnPlan = projection.GetReturnPlan("result", ReturnStrategy.Direct);

        // Should use FormatObjCBridgeCall — wraps IntPtr via GetNSObject/GetINativeObject
        Assert.Contains("result", returnPlan.PInvokeExpression);
        Assert.Contains("NSUrl", returnPlan.PInvokeExpression);

        // Parameter element: extract Handle for container bridging
        Assert.Equal("e.Handle", projection.GetParameterElementConversion("e"));

        // Return element: wrap IntPtr via ObjC bridge call
        var returnConv = projection.GetReturnElementConversion("e");
        Assert.NotNull(returnConv);
        Assert.Contains("NSUrl", returnConv!);

        Assert.Equal("Foundation.NSUrl", projection.PublicType);
        Assert.Equal("IntPtr", projection.PInvokeType);
        Assert.Null(projection.PInvokeAttribute);
        Assert.True(projection.UsesObjCContainerBridge);
        Assert.False(projection.RequiresSwiftWrapper);
        Assert.False(projection.ElementRequiresDisposal);
    }

    [Fact]
    public void ObjCBridgeableProjection_AcceptDispatchesToCorrectVisitOverload()
    {
        var projection = new ObjCBridgeableProjection("Foundation.NSUrl");
        // Verify Accept() calls Visit(ObjCBridgeableProjection) — compile-time exhaustive
        var visitor = new BridgeableVisitorProbe();
        var result = projection.Accept(visitor);
        Assert.True(result);
    }

    private class BridgeableVisitorProbe : IProjectionVisitor<bool>
    {
        public bool Visit(ObjCBridgeableProjection p) => true;
        // All other overloads return false
        public bool Visit(StringProjection p) => false;
        public bool Visit(BlittableProjection p) => false;
        public bool Visit(BoolProjection p) => false;
        public bool Visit(SimpleEnumProjection p) => false;
        public bool Visit(ClassProjection p) => false;
        public bool Visit(NonFrozenStructProjection p) => false;
        public bool Visit(FrozenWithMemoryProjection p) => false;
        public bool Visit(ArrayProjection p) => false;
        public bool Visit(DictionaryProjection p) => false;
        public bool Visit(SetProjection p) => false;
        public bool Visit(DataProjection p) => false;
        public bool Visit(OptionalProjection p) => false;
        public bool Visit(ExistentialProjection p) => false;
        public bool Visit(ClosureProjection p) => false;
        public bool Visit(AsyncProjection p) => false;
        public bool Visit(ObjCBridgedProjection p) => false;
        public bool Visit(ObjCRootedClassProjection p) => false;
        public bool Visit(NativeRemappedProjection p) => false;
        public bool Visit(TupleProjection p) => false;
        public bool Visit(DateProjection p) => false;
        public bool Visit(ResultProjection p) => false;
        public bool Visit(KeyPathProjection p) => false;
    }

    #endregion

    #region Unsupported Types Return Null

    [Fact]
    public void Project_TupleType_ReturnsNull()
    {
        var typeSpec = new TupleTypeSpec();
        var ctx = CreateContext();

        var projection = _factory.Project(typeSpec, ctx);

        Assert.Null(projection);
    }

    [Fact]
    public void Project_ClosureType_ReturnsClosureProjection()
    {
        var typeSpec = new ClosureTypeSpec();
        var ctx = CreateContext();

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<ClosureProjection>(projection);
        Assert.Equal("global::System.Action", projection.PublicType);
    }

    [Fact]
    public void Project_UnknownNamedType_ReturnsNull()
    {
        var typeSpec = new NamedTypeSpec("Unknown.Type");
        var ctx = CreateContext();

        var projection = _factory.Project(typeSpec, ctx);

        Assert.Null(projection);
    }

    #region Optional Concrete-Class Fallback (Path 3)

    // These tests pin the C# side of the concrete-class fallback that
    // WrapperValidation.IsOptionalWithReferenceInner Path 3 enables on the
    // Swift side. The Swift @_cdecl wrapper renders Optional<X> as
    // UnsafeMutableRawPointer? for these modules — the C# marshalling must
    // match. Swift-native classes (RealityFoundation.Entity etc.) use the
    // ClassProjection shape (.Payload.DangerousGetHandle() / MarshalFromSwiftObject),
    // NOT the ObjCBridgedProjection shape (.Handle / GetNSObject<T>), even
    // though both project to IntPtr through SwiftOptional<T>.

    [Fact]
    public void Project_OptionalConcreteClassFallback_RealityFoundation_UsesClassProjection()
    {
        // No TypeRecord, no ObjC prefix → Path 3 fires. The C# binding for
        // RealityFoundation.Entity follows the ISwiftObject convention with a
        // .Payload SafeHandle, so the inner projection must be ClassProjection.
        var ctx = CreateContext();
        var optional = new NamedTypeSpec("Swift.Optional");
        optional.GenericParameters.Add(new NamedTypeSpec("RealityFoundation.Entity"));

        var projection = _factory.Project(optional, ctx);

        Assert.NotNull(projection);
        var optProjection = Assert.IsType<OptionalProjection>(projection);
        Assert.IsType<ClassProjection>(optProjection.InnerProjection);
        Assert.Equal("RealityFoundation.Entity", optProjection.InnerProjection.PublicType);
    }

    [Fact]
    public void Project_OptionalConcreteClassFallback_RealityKitNonPrefixed_UsesClassProjection()
    {
        // AnchorEntity has no "RE" prefix → Path 2 (HasObjCClassPrefix) misses,
        // Path 3 fires. RealityKit ships Swift-native classes, so the C# side
        // must be ClassProjection.
        var ctx = CreateContext();
        var optional = new NamedTypeSpec("Swift.Optional");
        optional.GenericParameters.Add(new NamedTypeSpec("RealityKit.AnchorEntity"));

        var projection = _factory.Project(optional, ctx);

        Assert.NotNull(projection);
        var optProjection = Assert.IsType<OptionalProjection>(projection);
        Assert.IsType<ClassProjection>(optProjection.InnerProjection);
    }

    [Fact]
    public void Project_OptionalObjCPrefixedSceneKit_StillUsesObjCBridgedProjection()
    {
        // SCNNode has the "SC" prefix → Path 2 fires before Path 3, returning
        // ObjCBridgedProjection. This is the correct C# shape for NSObject-
        // derived classes that expose .Handle. Path 3 only catches names that
        // Path 2 already rejected, so ObjC-prefixed SceneKit types must not
        // regress.
        var ctx = CreateContext();
        var optional = new NamedTypeSpec("Swift.Optional");
        optional.GenericParameters.Add(new NamedTypeSpec("SceneKit.SCNNode"));

        var projection = _factory.Project(optional, ctx);

        Assert.NotNull(projection);
        var optProjection = Assert.IsType<OptionalProjection>(projection);
        Assert.IsType<ObjCBridgedProjection>(optProjection.InnerProjection);
    }

    #endregion

    [Fact]
    public void Project_FrozenWithMemoryManagement_ReturnsFrozenWithMemoryProjection()
    {
        // Frozen + RequiresMemoryManagement (ClassWithBufferStruct) — P/Invoke returns .Buffer
        var db = new MockTypeDatabase();
        db.AddType("TestModule.ManagedFrozen", new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "ManagedFrozen"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.ManagedFrozen"),
            MetadataAccessor = "",
            Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Struct
        });
        var ctx = CreateContext(db);
        var typeSpec = new NamedTypeSpec("TestModule.ManagedFrozen");

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<FrozenWithMemoryProjection>(projection);
        Assert.Equal("TestModule.ManagedFrozen", projection.PublicType);
        Assert.Equal("TestModule.ManagedFrozen.Buffer", projection.PInvokeType);
    }

    #endregion

    #region FrozenWithMemoryProjection

    [Fact]
    public void FrozenWithMemoryProjection_ParameterPlan_UsesPayloadBuffer()
    {
        var projection = new FrozenWithMemoryProjection("TestModule.ManagedFrozen");
        var plan = projection.GetParameterPlan("item");

        Assert.Equal("itemDisposable.Buffer", plan.PInvokeExpression);
        Assert.Single(plan.SetupStatements);
        var usingStmt = Assert.IsType<MarshalStatement.Using>(plan.SetupStatements[0]);
        Assert.Equal("PayloadBuffer<TestModule.ManagedFrozen.Buffer>", usingStmt.Type);
        Assert.Equal("itemDisposable", usingStmt.Name);
        Assert.Equal("item.PayloadBuffer", usingStmt.InitExpression);
    }

    [Fact]
    public void FrozenWithMemoryProjection_ReturnPlan_Direct_MarshalFromSwiftConsuming()
    {
        var projection = new FrozenWithMemoryProjection("TestModule.ManagedFrozen");
        var plan = projection.GetReturnPlan("result", ReturnStrategy.Direct);

        // The by-value (Direct) return owns the C# stack temporary `result` — the Swift
        // value moved out of the callee carrying +1 on its heap fields. NewFromPayload
        // makes an InitializeWithCopy duplicate for the wrapper, so the temporary must be
        // value-witness-destroyed afterwards or its +1 leaks. MarshalFromSwiftObjectConsuming
        // copies then destroys the owned temporary; plain MarshalFromSwiftObject would leak.
        Assert.True(plan.RequiresUnsafe);
        Assert.Equal("SwiftMarshal.MarshalFromSwiftObjectConsuming<TestModule.ManagedFrozen>(&result)", plan.PInvokeExpression);
    }

    [Fact]
    public void FrozenWithMemoryProjection_ReturnPlan_IndirectResult_MarshalFromSwiftDirect()
    {
        var projection = new FrozenWithMemoryProjection("TestModule.ManagedFrozen");
        var plan = projection.GetReturnPlan("result", ReturnStrategy.IndirectResult);

        Assert.False(plan.RequiresUnsafe);
        Assert.Equal("SwiftMarshal.MarshalFromSwiftObject<TestModule.ManagedFrozen>(result)", plan.PInvokeExpression);

        var outBufferPlan = projection.GetReturnPlan("_optRetPtr", ReturnStrategy.OutBuffer);

        Assert.Equal("SwiftMarshal.MarshalFromSwiftObject<TestModule.ManagedFrozen>(_optRetPtr)", outBufferPlan.PInvokeExpression);
    }

    [Fact]
    public void FrozenWithMemoryProjection_ContainerCarrier_UsesMetadataBearingWrapper()
    {
        var projection = new FrozenWithMemoryProjection("TestModule.ManagedFrozen");
        Assert.Equal("TestModule.ManagedFrozen.Buffer", projection.ContainerTypeName);
        Assert.Equal("TestModule.ManagedFrozen", projection.SwiftContainerGenericType);

        Assert.Equal("TestModule.ManagedFrozen", projection.MarshalFromSwiftType);

        // Generic containers take the metadata-bearing wrapper directly. Extracting a nested
        // .Buffer would both lose the Swift metadata and require a pin lifetime inside the Select.
        Assert.Null(projection.GetParameterElementConversion("e"));
        Assert.Null(projection.GetReturnElementConversion("e"));
    }

    [Fact]
    public void OptionalProjection_FrozenWithMemory_ContainerTypeName()
    {
        // Both ContainerTypeName and SwiftContainerGenericType use the inner's MarshalFromSwiftType
        // (the bare wrapper type), NOT its `.Buffer` struct. SwiftOptional<T> carries its payload by
        // metadata through the wrapper class, so SwiftOptional<TStruct> is the correct element type
        // whether or not TStruct has a nested `.Buffer`. The `.Buffer` form is a hard compile error
        // for handle-backed FrozenWithMemory wrappers (e.g. SwiftClosedRange<T>), which have no
        // nested `.Buffer` despite being frozen + memory-managed.
        var inner = new FrozenWithMemoryProjection("TestModule.ManagedFrozen");
        var optional = new OptionalProjection(inner);

        Assert.Equal("SwiftOptional<TestModule.ManagedFrozen>", optional.ContainerTypeName);
        Assert.Equal("SwiftOptional<TestModule.ManagedFrozen>", optional.SwiftContainerGenericType);
    }

    #endregion

    #region ResultProjection

    [Fact]
    public void Project_SwiftResult_ReturnsResultProjection()
    {
        var typeSpec = new NamedTypeSpec("Swift.Result",
            new NamedTypeSpec("Swift.String"), new NamedTypeSpec("Swift.Bool"));
        var ctx = CreateContext();

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<ResultProjection>(projection);
    }

    [Fact]
    public void ResultProjection_ReturnPlan_UsesMarshalFromSwift()
    {
        var success = new StringProjection();
        var failure = new BlittableProjection("int");
        var proj = new ResultProjection(success, failure);

        var plan = proj.GetReturnPlan("result", ReturnStrategy.IndirectResult);
        Assert.Contains("MarshalFromSwiftObject<SwiftResult<", plan.SetupStatements[0].ToString());
    }

    [Fact]
    public void ResultProjection_ParameterPlan_ThrowsNotSupported()
    {
        var success = new BlittableProjection("int");
        var failure = new BlittableProjection("nint");
        var proj = new ResultProjection(success, failure);

        Assert.Throws<NotSupportedException>(() => proj.GetParameterPlan("myResult"));

        Assert.Equal("IntPtr", proj.PInvokeType);
        Assert.Null(proj.PInvokeAttribute);

        Assert.False(proj.RequiresSwiftWrapper);

        Assert.Equal("SwiftResult<int, nint>", proj.PublicType);
    }

    [Fact]
    public void ResultProjection_Accept_VisitsResultProjection()
    {
        var success = new BlittableProjection("int");
        var failure = new BlittableProjection("nint");
        var proj = new ResultProjection(success, failure);
        var visitor = new ProjectionVisitorTests.TypeNameCollectorVisitor();
        var result = proj.Accept(visitor);
        Assert.Equal("ResultProjection", result);
    }

    [Fact]
    public void Project_OptionalClass_FromAutoBridgeModule_ExplicitDBRecord()
    {
        // Optional<RealityKit.Entity> when Entity is materialized in the cross-module DB:
        // the inner ClassProjection projects to "Entity?" (NOT SwiftOptional<IntPtr>).
        // This is the path Bug #15's fix needs to drive every Optional<class> case through.
        var db = new MockTypeDatabase();
        db.AddType("RealityKit.Entity", new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("RealityKit", "Entity"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("RealityKit.Entity"),
            MetadataAccessor = "",
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class
        });
        var ctx = CreateContext(db);
        var typeSpec = new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("RealityKit.Entity"));

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        var opt = Assert.IsType<OptionalProjection>(projection);
        Assert.Equal("RealityKit.Entity?", opt.PublicType);
    }

    [Fact]
    public void Project_SwiftResult_NullWhenInnerFails()
    {
        // Result with unresolvable inner type → null
        var typeSpec = new NamedTypeSpec("Swift.Result",
            new NamedTypeSpec("Unknown.Type"), new NamedTypeSpec("Swift.Bool"));
        var ctx = CreateContext();

        var projection = _factory.Project(typeSpec, ctx);
        Assert.Null(projection);
    }

    /// <summary>
    /// A returned <c>Result&lt;T, any Error&gt;</c> names its failure arm by the error's own carrier, so
    /// the failure a caller reads out is an <c>AnyError</c>, not the raw one-protocol container. Both
    /// spellings of <c>any Error</c> the parser produces take the same route.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Project_SwiftResult_AnyErrorFailure_NamesTheErrorCarrier(bool protocolListSpelling)
    {
        TypeSpec anyError = protocolListSpelling
            ? new ProtocolListTypeSpec(new[] { new NamedTypeSpec("Swift.Error") })
            : new NamedTypeSpec("Swift.Error") { IsAny = true };
        var typeSpec = new NamedTypeSpec("Swift.Result", new NamedTypeSpec("Swift.Bool"), anyError);

        var db = new MockTypeDatabase();
        db.AddType("Swift.Error", new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftError"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Error"),
            MetadataAccessor = "",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Protocol
        });

        var projection = Assert.IsType<ResultProjection>(_factory.Project(typeSpec, CreateContext(db)));

        Assert.Equal("SwiftResult<bool, Swift.Foundation.AnyError>", projection.PublicType);
        Assert.Equal(projection.PublicType, projection.MarshalFromSwiftType);
        Assert.Equal("SwiftResult<bool, Swift.Foundation.AnyError>", projection.SwiftContainerGenericType);
        Assert.Contains("MarshalFromSwiftObject<SwiftResult<bool, Swift.Foundation.AnyError>>",
            projection.GetReturnPlan("result", ReturnStrategy.IndirectResult).SetupStatements[0].ToString());
    }

    /// <summary>
    /// Swift stores <c>any Error</c> in a collection as one boxed reference, while a collection
    /// projection carries existential elements as the five-word opaque container: such a collection
    /// has no projection, rather than one that reads past the first element.
    /// </summary>
    [Theory]
    [InlineData("array")]
    [InlineData("dictionaryValue")]
    [InlineData("resultSuccess")]
    [InlineData("optionalArray")]
    public void Project_CollectionOfAnyError_HasNoProjection(string shape)
    {
        TypeSpec AnyError() => new ProtocolListTypeSpec(new[] { new NamedTypeSpec("Swift.Error") });
        var errors = new NamedTypeSpec("Swift.Array", AnyError());
        TypeSpec typeSpec = shape switch
        {
            "array" => errors,
            "dictionaryValue" => new NamedTypeSpec("Swift.Dictionary", new NamedTypeSpec("Swift.String"), AnyError()),
            "resultSuccess" => new NamedTypeSpec("Swift.Result", errors, AnyError()),
            _ => new NamedTypeSpec("Swift.Optional", errors),
        };

        var db = new MockTypeDatabase();
        db.AddType("Swift.Error", new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftError"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Error"),
            MetadataAccessor = "",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Protocol
        });

        Assert.Null(_factory.Project(typeSpec, CreateContext(db)));
    }

    [Fact]
    public void ResultProjection_ContainerTypeName_UsesInnerMarshalTypes()
    {
        var success = new ClassProjection("MyApp.FetchData");
        var failure = new NonFrozenStructProjection("MyApp.FetchError");
        var proj = new ResultProjection(success, failure);

        Assert.Contains("SwiftResult<MyApp.FetchData, MyApp.FetchError>", proj.ContainerTypeName);
    }

    #endregion

    #region Optional<typealias-to-primitive>

    [Fact]
    public void Project_FoundationTimeInterval_ResolvesToDouble()
    {
        // Foundation.TimeInterval is a typealias to Swift.Double. The ABI parser preserves
        // the alias name in NamedTypeSpec when it's nested inside Optional (parsed via
        // printedName instead of CreateTypeSpec). Without the typealias fallback, DB lookup
        // misses (no TypeRecord for an alias) and Optional<TimeInterval> drops to
        // Swift.SwiftOptional<IntPtr> instead of double?.
        var typeSpec = new NamedTypeSpec("Foundation.TimeInterval");
        var ctx = CreateContext();

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<BlittableProjection>(projection);
        Assert.Equal("double", projection.PublicType);
    }

    [Fact]
    public void Project_OptionalFoundationTimeInterval_ResolvesToNullableDouble()
    {
        // Optional<Foundation.TimeInterval> wraps the primitive resolution above into a
        // nullable double, matching the public surface for RealityFoundation animation
        // properties (TrimStart/TrimEnd/TrimDuration on every …Animation type).
        var typeSpec = new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Foundation.TimeInterval"));
        var ctx = CreateContext();

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        var opt = Assert.IsType<OptionalProjection>(projection);
        Assert.Equal("double?", opt.PublicType);
    }

    [Fact]
    public void Project_DarwinOSStatus_ResolvesToInt()
    {
        // RC-CLOSURE: Darwin.OSStatus is a typealias to Swift.Int32. The factory
        // returns BlittableProjection(aliasCsName) using the dictionary value
        // verbatim as the C# type name, so the dictionary MUST hold C# keywords
        // ("int", not "int32") or generated signatures (eg the AudioGenerator
        // PlayAudio render handler) won't compile. Companion to the resolver-level
        // test at TypeResolverTests.PrimitiveAliasStrategy_ResolvesOSStatusToInt32.
        var typeSpec = new NamedTypeSpec("Darwin.OSStatus");
        var ctx = CreateContext();

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<BlittableProjection>(projection);
        Assert.Equal("int", projection.PublicType);
    }

    [Fact]
    public void Project_AVFAudioAVAudioFrameCount_ResolvesToUInt()
    {
        // RC-CLOSURE companion to OSStatus above: AVFAudio.AVAudioFrameCount is a
        // typealias to Swift.UInt32. Same contract — the dictionary value is
        // emitted verbatim, so "uint" is required (not "uint32").
        var typeSpec = new NamedTypeSpec("AVFAudio.AVAudioFrameCount");
        var ctx = CreateContext();

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<BlittableProjection>(projection);
        Assert.Equal("uint", projection.PublicType);
    }

    [Fact]
    public void Project_AVFAudioAVAudioFramePosition_ResolvesToLong()
    {
        // Third member of the AVFAudio/Darwin alias batch — Int64 maps to "long".
        var typeSpec = new NamedTypeSpec("AVFAudio.AVAudioFramePosition");
        var ctx = CreateContext();

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<BlittableProjection>(projection);
        Assert.Equal("long", projection.PublicType);
    }

    #endregion

    #region Optional<generic-param> with sugared parameter name

    [Fact]
    public void Project_SugaredGenericParamName_ResolvesViaContext()
    {
        // Apple framework ABI JSON often emits sugared generic parameter names
        // (e.g., "Value", "Element", "SignedType") directly as TypeNominal names instead of
        // the τ_0_0 form. IsGenericTypeParameter's shape check would miss "Value" (multi-char,
        // no τ_ prefix), so the factory must trust GenericContext.TryResolve as the
        // authoritative signal.
        var ctx = new ProjectionContext
        {
            TypeDatabase = new MockTypeDatabase(),
            GenericContext = new GenericContext(new Dictionary<string, GenericParameterCSName>
            {
                ["Value"] = new GenericParameterCSName("TValue")
            })
        };
        var typeSpec = new NamedTypeSpec("Value");

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.IsType<BlittableProjection>(projection);
        Assert.Equal("TValue", projection.PublicType);
    }

    [Fact]
    public void Project_OptionalSugaredGenericParam_ResolvesToNullableMappedName()
    {
        // Optional<Value> on FromToByAnimation<Value> / SampledAnimation<Value> — must form
        // OptionalProjection(BlittableProjection("TValue")) so the public surface is TValue?
        // instead of Swift.SwiftOptional<IntPtr>.
        var ctx = new ProjectionContext
        {
            TypeDatabase = new MockTypeDatabase(),
            GenericContext = new GenericContext(new Dictionary<string, GenericParameterCSName>
            {
                ["Value"] = new GenericParameterCSName("TValue")
            })
        };
        var typeSpec = new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Value"));

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        var opt = Assert.IsType<OptionalProjection>(projection);
        Assert.Equal("TValue?", opt.PublicType);
    }

    [Fact]
    public void Project_TauStyleGenericParam_StillResolvesViaContext()
    {
        // The shape-based check (τ_0_0) keeps working — context resolution is preferred
        // but the τ_-prefixed form must continue to resolve too.
        var ctx = new ProjectionContext
        {
            TypeDatabase = new MockTypeDatabase(),
            GenericContext = new GenericContext(new Dictionary<string, GenericParameterCSName>
            {
                ["τ_0_0"] = new GenericParameterCSName("T0")
            })
        };
        var typeSpec = new NamedTypeSpec("τ_0_0");

        var projection = _factory.Project(typeSpec, ctx);

        Assert.NotNull(projection);
        Assert.Equal("T0", projection.PublicType);
    }

    [Fact]
    public void Project_UnresolvedGenericParam_ReturnsNull()
    {
        // No GenericContext entry → cannot project. Caller treats null as the original
        // "unsupported" signal. The fix must not synthesize a name blindly.
        var typeSpec = new NamedTypeSpec("Value");
        var ctx = CreateContext();

        var projection = _factory.Project(typeSpec, ctx);

        Assert.Null(projection);
    }

    #endregion

    #region Helpers

    private static ProjectionContext CreateContext(ITypeDatabase? db = null)
    {
        return new ProjectionContext
        {
            TypeDatabase = db ?? new MockTypeDatabase()
        };
    }

    /// <summary>
    /// Minimal ITypeDatabase for factory tests.
    /// </summary>
    private class MockTypeDatabase : ITypeDatabase
    {
        private readonly Dictionary<string, TypeRecord> _types = new();

        public void AddType(string moduleQualifiedName, TypeRecord record)
        {
            _types[moduleQualifiedName] = record;
        }

        public bool IsTypeProcessed(SwiftTypeName swiftTypeName) =>
            _types.ContainsKey(swiftTypeName.ModuleQualifiedName);

        public bool TryGetTypeRecord(SwiftTypeName swiftTypeName, [NotNullWhen(returnValue: true)] out TypeRecord? record)
        {
            return _types.TryGetValue(swiftTypeName.ModuleQualifiedName, out record);
        }

        public string GetLibraryPath(string moduleName) => "";

        public string? AsyncLibraryName => null;

        public void UpdateTypeRecord(SwiftTypeName name, TypeRecord record) { }
    }

    #endregion
}
