// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Reflection;
using BindingsGeneration.Demangling;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Protocols declared in Objective-C and imported into Swift (<c>NSCopying</c>, <c>UIInteraction</c>,
/// or a protocol from the ObjC half of a mixed framework). Their existential is one object pointer,
/// exactly like a Swift-declared <c>@objc</c> protocol's, and their USR is a Clang
/// <c>c:objc(pl)…</c> one with no Swift mangling. These tests pin:
/// <list type="bullet">
/// <item>recognition by USR, with no type record;</item>
/// <item>projection to the platform or companion interface, and safe refusal when none resolves
///   (never the five-word Swift container);</item>
/// <item>the expressions that cross the value (Handle out, existing peer first back in);</item>
/// <item>class conformances to such protocols, from both ABI producers, surfacing as the interface.</item>
/// </list>
/// </summary>
public class ImportedObjCProtocolExistentialTests
{
    private static NamedTypeSpec Imported(string qualified, string raw)
        => new(qualified) { Usr = $"c:objc(pl){raw}" };

    private static ProtocolListTypeSpec Any(NamedTypeSpec protocol) => new(new[] { protocol });

    private static NamedTypeSpec Optional(TypeSpec inner) => new("Swift.Optional", inner);

    private static NamedTypeSpec Array(TypeSpec element) => new("Swift.Array", element);

    private static IDisposable Surface(params (string Namespace, string Name, AppleTypeSurfaceKind Kind)[] types)
    {
        var byFullName = new Dictionary<string, AppleTypeSurfaceEntry>(StringComparer.Ordinal);
        var byBareName = new Dictionary<string, AppleTypeSurfaceEntry>(StringComparer.Ordinal);
        foreach (var (ns, name, kind) in types)
        {
            var entry = new AppleTypeSurfaceEntry(name, ns, kind, null, false);
            byFullName[$"{ns}.{name}"] = entry;
            byBareName[name] = entry;
        }
        return AppleTypeSurfaceIndex.OverrideDefaultForTest(new AppleTypeSurfaceIndex(byFullName, byBareName));
    }

    private static IDisposable PlatformSurface() => Surface(
        ("Foundation", "INSCopying", AppleTypeSurfaceKind.Protocol),
        ("Foundation", "INSObjectProtocol", AppleTypeSurfaceKind.Protocol),
        ("Foundation", "INSUrlSessionDelegate", AppleTypeSurfaceKind.Protocol),
        ("Foundation", "NSObject", AppleTypeSurfaceKind.Class),
        ("UIKit", "IUIInteraction", AppleTypeSurfaceKind.Protocol));

    private static TypeDatabase EmptyDatabase() => new();

    #region Recognition and projection

    [Fact]
    public void ImportedProtocolUsr_IsObjCProtocol_WithoutAnyRecord()
    {
        var db = EmptyDatabase();
        Assert.True(ExistentialHandler.IsObjCProtocolExistentialSpec(Any(Imported("Foundation.NSCopying", "NSCopying")), db));
        Assert.True(ExistentialHandler.IsObjCProtocolExistentialSpec(
            Optional(Any(Imported("Foundation.NSCopying", "NSCopying"))), db, out var isOptional));
        Assert.True(isOptional);
    }

    [Fact]
    public void SwiftDeclaredObjCUsr_IsNotTreatedAsImported()
    {
        // `c:@M@Kit@objc(pl)Name` is a Swift-declared @objc protocol; it keeps its record-driven path.
        var spec = new NamedTypeSpec("Kit.Shape") { Usr = "c:@M@Kit@objc(pl)Shape" };
        Assert.False(ExistentialHandler.IsImportedObjCProtocolUsr(spec.Usr));
        Assert.False(ExistentialHandler.IsObjCProtocolExistentialSpec(Any(spec), EmptyDatabase()));
    }

    [Theory]
    [InlineData("Foundation.NSCopying", "NSCopying", "global::Foundation.INSCopying")]
    // The Swift name differs from the Objective-C one; the platform binding uses the Swift name.
    [InlineData("ObjectiveC.NSObjectProtocol", "NSObject", "global::Foundation.INSObjectProtocol")]
    // The platform binding's acronym convention.
    [InlineData("Foundation.URLSessionDelegate", "NSURLSessionDelegate", "global::Foundation.INSUrlSessionDelegate")]
    public void ImportedProtocol_ProjectsPlatformInterface(string swiftName, string raw, string expected)
    {
        using var surface = PlatformSurface();
        var db = EmptyDatabase();
        var existential = Any(Imported(swiftName, raw));

        Assert.Equal(expected, ExistentialHandler.GetObjCNativeInterfaceForSpec(existential, db));
        Assert.Equal(expected, new ExistentialHandler(db).GetPublicExistentialType(existential));
        Assert.False(ExistentialHandler.HasUnsupportedObjCProtocolExistentialPosition(existential, db));
        Assert.False(ExistentialHandler.HasUnsupportedObjCProtocolExistentialPosition(Optional(existential), db));
    }

    [Fact]
    public void ImportedProtocol_WithNoResolvableInterface_IsRefused()
    {
        // No interface to project means no correct C# type: the member is withheld rather than
        // degraded to `object` over a five-word Swift container Swift would read as one pointer.
        using var surface = Surface();
        var db = EmptyDatabase();
        var existential = Any(Imported("ThirdKit.KitObserving", "KitObserving"));

        Assert.Null(ExistentialHandler.GetObjCNativeInterfaceForSpec(existential, db));
        Assert.True(ExistentialHandler.HasUnsupportedObjCProtocolExistentialPosition(existential, db));
        Assert.True(ExistentialHandler.HasUnsupportedObjCProtocolExistentialPosition(Optional(existential), db));
    }

    [Fact]
    public void ImportedProtocol_InAContainer_StaysRefused()
    {
        using var surface = PlatformSurface();
        var db = EmptyDatabase();
        Assert.True(ExistentialHandler.HasUnsupportedObjCProtocolExistentialPosition(
            Array(Any(Imported("Foundation.NSCopying", "NSCopying"))), db));
    }

    [Fact]
    public void ImportedProtocol_DoesNotResolveToANonProtocolSurfaceType()
    {
        using var surface = Surface(("Kit", "IKitThing", AppleTypeSurfaceKind.Class));
        Assert.Null(ExistentialHandler.GetObjCNativeInterfaceForSpec(
            Any(Imported("Kit.KitThing", "KitThing")), EmptyDatabase()));
    }

    #endregion

    #region Crossing expressions

    [Fact]
    public void PlatformInterfaceReturn_ResolvesTheObjectsOwnClassBeforeTheProtocolWrapper()
    {
        // The platform's interface-keyed lookup alone builds a protocol wrapper for any object without
        // a peer (an NSString would come back as a wrapper, not an NSString); the runtime helper
        // resolves the object's own class first and keeps the wrapper as the fallback.
        var owned = ExistentialHandler.ObjCExistentialFromPointer(
            "global::Foundation.INSCopying", proxyClassName: null, "global::Foundation.INSCopying", "result", owned: true);
        Assert.Contains("SwiftMarshal.ObjCNativeFromPayload<global::Foundation.INSCopying>(result, true)", owned);
        Assert.DoesNotContain("GetINativeObject", owned);

        var borrowed = ExistentialHandler.ObjCExistentialFromPointer(
            "global::Foundation.INSCopying", proxyClassName: null, "global::Foundation.INSCopying", "p", owned: false);
        Assert.Contains("SwiftMarshal.ObjCNativeFromPayload<global::Foundation.INSCopying>(p, false)", borrowed);
    }

    [Fact]
    public void SwiftDeclaredObjCReturn_LooksUpTheExistingPeerBeforeBuildingAProxy()
    {
        var owned = ExistentialHandler.ObjCExistentialFromPointer("IShape", "ShapeProxy", nativeInterface: null, "result", owned: true);
        Assert.Contains("SwiftMarshal.ObjCPeerFromPayload<IShape>(result,", owned);
        Assert.Contains("new ShapeProxy(", owned);
        Assert.Contains("ownsContainer: true", owned);

        var borrowed = ExistentialHandler.ObjCExistentialFromPointer("IShape", "ShapeProxy", nativeInterface: null, "raw", owned: false);
        Assert.Contains("SwiftMarshal.ObjCPeerFromBorrowedPayload<IShape>(raw,", borrowed);
        // A borrowed object's new proxy takes and owns its own reference, so it outlives the call.
        Assert.Contains("Payload0 = global::Swift.Runtime.Arc.UnknownObjectRetain(__p) }, ownsContainer: true", borrowed);
    }

    [Fact]
    public void PlatformInterfaceArgument_PassesTheLiveHandle()
    {
        Assert.Contains("SwiftHandleGuard.GetLiveObjCArgumentHandle(value, \"value\")",
            ExistentialHandler.ObjCNativeArgumentHandle("value", "value"));
        Assert.Contains("SwiftHandleGuard.GetLiveObjCHandleOrZero(value)",
            ExistentialHandler.ObjCNativeOptionalArgumentHandle("value"));
    }

    [Fact]
    public void PlatformInterfaceOwnedHandOff_HoldsTheValueUntilRetained()
    {
        // A callback result handed to Swift at +1 is often a fresh wrapper nothing else references;
        // the value must stay reachable until the retain is taken.
        var handOff = ExistentialHandler.ObjCNativeOwnedHandOff("result", "result");
        var retain = handOff.IndexOf("Arc.UnknownObjectRetain(", StringComparison.Ordinal);
        var keepAlive = handOff.IndexOf("GC.KeepAlive(__object)", StringComparison.Ordinal);
        Assert.True(retain >= 0 && keepAlive > retain, handOff);
        Assert.Contains("GetLiveObjCArgumentHandle(__object, \"result\")", handOff);
    }

    [Fact]
    public void SwiftDeclaredObjCArgument_SwiftObjectLendsItsPointer_OnlyAManagedImplementationIsBoxed()
    {
        // A Swift-declared @objc protocol exports no Swift conformance descriptor, so boxing a
        // Swift object (a generated class conforming to it) threw on every call. The wrapper lane
        // must lend such an object's own pointer as the container's first word, and keep the
        // factory for a plain managed implementation only.
        var cs = EmitSwiftDeclaredObjCArgumentWrapper();

        var lend = cs.IndexOf("if (shape is Swift.Runtime.ISwiftObject shapeSwiftObj)", StringComparison.Ordinal);
        var box = cs.IndexOf("ExistentialContainerFactory.GetOrCreate<", StringComparison.Ordinal);
        Assert.True(lend >= 0, cs);
        Assert.True(box > lend, "the factory runs only in the managed-implementation arm");
        Assert.Contains("Payload0 = global::Swift.Runtime.SwiftHandleGuard.GetLiveHandle(shapeSwiftObj)", cs);
        // The borrowed object is pinned across the call, and the borrowed pointer is never destroyed.
        Assert.Contains("shapeKeepAlive = shapeSwiftObj;", cs);
        Assert.DoesNotContain("shapeOwns = true", cs);
    }

    private static string EmitSwiftDeclaredObjCArgumentWrapper()
    {
        const string module = "TestModule";
        var db = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        db.AddModuleDatabase(swiftModule);
        var testModule = new ModuleTypeDatabase(module, "/tmp/TestModule.dylib");
        testModule.RegisterType(SwiftTypeName.FromModuleQualifiedName($"{module}.Shape"), new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName(module, "IShape"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{module}.Shape"),
            MetadataAccessor = "",
            Flags = TypeRecordFlags.ObjCProtocol | TypeRecordFlags.ClassBound,
            Kind = TypeRecordKind.Protocol,
        });
        testModule.RegisterType(SwiftTypeName.FromModuleQualifiedName($"{module}.Loader"), new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName(module, "Loader"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{module}.Loader"),
            MetadataAccessor = "$s10TestModule6LoaderCMa",
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class,
        });
        db.AddModuleDatabase(testModule);

        var moduleDecl = new ModuleDecl
        {
            Name = module, Properties = new(), Methods = new(), Types = new(), Dependencies = new(),
            Protocols = new(), ParentDecl = null, ModuleDecl = null,
        };
        var loader = new ClassDecl
        {
            Name = "Loader",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{module}.Loader"),
            MangledName = "$s10TestModule6LoaderCN",
            Properties = new(), Methods = new(), Types = new(), Operators = new(), Subscripts = new(),
            GenericParameters = new(), Conformances = new(), ParentDecl = moduleDecl, ModuleDecl = moduleDecl,
        };
        moduleDecl.Types.Add(loader);

        ArgumentDecl Arg(string name, TypeSpec spec) => new()
        {
            Name = name, PrivateName = name, SwiftTypeSpec = spec, IsInOut = false, IsGeneric = false,
            ParentDecl = null, ModuleDecl = moduleDecl,
        };
        var method = new MethodDecl
        {
            Name = "handle",
            MangledName = "$s10TestModule6LoaderC6handleyyAA5Shape_pF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                Arg(string.Empty, TupleTypeSpec.Empty),
                Arg("shape", new ProtocolListTypeSpec(new[] { new NamedTypeSpec($"{module}.Shape") })),
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = loader,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            UsesCdeclMethodWrapper = true,
        };
        loader.Methods.Add(method);

        var csOutput = new StringWriter();
        new MethodHandler(new NullLogger<MethodHandler>()).Emit(
            new CSharpWriter(csOutput), new SwiftWriter(new StringWriter()), new MethodEnvironment(method, db),
            new Conductor(new NullLoggerFactory()), TypeHandlerContext.Empty);
        return csOutput.ToString();
    }

    [Fact]
    public void ProtocolProxy_OptionalObjCExistentialArgument_ReadsOneNullablePointer()
    {
        // Swift hands a receiver `(any P)?` for an @objc P as one nullable object pointer. The
        // default Optional carrier, SwiftOptional<IntPtr>, is a word plus a tag byte: it reads past
        // the slot and takes the next byte for the case.
        using var surface = PlatformSurface();
        var cs = EmitObjCExistentialProxy();
        var receiver = ReceiverBody(cs, "takeOptional");
        Assert.Contains("MarshalFromSwift<IntPtr>(", receiver);
        Assert.DoesNotContain("SwiftOptional<global::System.IntPtr>", receiver);
        Assert.Contains("SwiftMarshal.ObjCNativeFromPayload<global::Foundation.INSCopying>(", receiver);
    }

    [Fact]
    public void ProtocolProxy_WitnessDispatchedObjCExistentialReturn_ReadsOnePointerAndBuildsNoProxy()
    {
        // The Swift accessor returns the existential in a heap cell, which for an @objc protocol is
        // one object pointer. A protocol declared in Objective-C has no generated proxy, so building
        // one named after it referenced a type that does not exist; the five-word container read
        // also ran past the cell.
        using var surface = PlatformSurface();
        var cs = EmitObjCExistentialProxy();
        Assert.Contains("SwiftMarshal.ObjCNativeFromPayload<global::Kit.IRequesting>(", cs);
        Assert.DoesNotContain("RequestingProxy", cs);
        Assert.DoesNotContain("NSCopyingProxy", cs);
        Assert.DoesNotContain("Unsafe.Read<Swift.Runtime.ExistentialContainer1>", cs);
        Assert.Contains("Unsafe.Read<IntPtr>(", cs);
    }

    [Fact]
    public void WitnessDispatch_PlatformProtocolReturn_ReadsThePlatformObjectFromAOnePointerCell()
    {
        // A requirement returning a platform protocol was refused: that protocol has no type record,
        // and the bridged-name filter dropped it from the Swift cell type, so C# threw on every
        // Swift conformer.
        using var surface = PlatformSurface();
        var (db, source) = BuildObjCExistentialSource();
        var swift = new StringWriter();
        new WitnessDispatchEmitter(db, NullLogger.Instance, "Kit").EmitWitnessDispatchFunctions(new SwiftWriter(swift), source);
        Assert.Contains("UnsafeMutablePointer<any Foundation.NSCopying>", swift.ToString());

        var cs = EmitObjCExistentialProxy();
        var start = cs.IndexOf("INSCopying MakeCopying()", StringComparison.Ordinal);
        Assert.True(start >= 0, cs);
        var body = cs[start..cs.IndexOf(" MakeRequesting()", start, StringComparison.Ordinal)];
        Assert.True(body.Contains("SwiftMarshal.ObjCNativeFromPayload<global::Foundation.INSCopying>(", StringComparison.Ordinal), body);
        Assert.Contains("Unsafe.Read<IntPtr>(", body);
        Assert.DoesNotContain("NotSupportedException", body);
    }

    [Fact]
    public void SwiftDeclaredObjCProtocolOwnedHandOff_PassesASwiftObjectsOwnPointer()
    {
        // A Swift object is its own @objc existential. Boxing it as a Swift existential asks for a
        // witness table its @objc conformance does not have, which threw inside a callback.
        var handOff = ExistentialHandler.ObjCSwiftOwnedHandOff("result", "global::Kit.IShape", "global::Kit.ShapeProxy");
        var swiftArm = handOff.IndexOf("is global::Swift.Runtime.ISwiftObject", StringComparison.Ordinal);
        var carrier = handOff.IndexOf("CreateOwnedClassCarrier<global::Kit.IShape>(__value, static __v => new global::Kit.ShapeProxy(__v))", StringComparison.Ordinal);
        Assert.True(swiftArm >= 0 && carrier > swiftArm, handOff);
        Assert.True(handOff.IndexOf("Arc.UnknownObjectRetain", StringComparison.Ordinal)
            < handOff.IndexOf("GC.KeepAlive(__swift)", StringComparison.Ordinal), handOff);
    }

    [Fact]
    public void ProtocolProxy_DisposedProxyLendsNoPointer()
    {
        // The owned hand-off lends a Swift object's own pointer through SwiftHandleGuard, which
        // refuses a zero handle. A disposed proxy's container still names the reference it released.
        var cs = EmitObjCExistentialProxy();
        var line = cs.Split('\n').Single(l => l.Contains("ISwiftObject.SwiftHandle =>", StringComparison.Ordinal));
        Assert.Contains("_disposed", line);
    }

    /// <summary>The <c>[UnmanagedCallersOnly]</c> receiver body for <paramref name="member"/>.</summary>
    private static string ReceiverBody(string cs, string member)
    {
        var start = cs.IndexOf("UnmanagedCallersOnly", cs.IndexOf($"_{member}_", StringComparison.Ordinal) - 400, StringComparison.Ordinal);
        Assert.True(start >= 0, cs);
        var end = cs.IndexOf("[global::System.Runtime.InteropServices.UnmanagedCallersOnly", start + 30, StringComparison.Ordinal);
        return end < 0 ? cs[start..] : cs[start..end];
    }

    /// <summary>
    /// The proxy of a Swift protocol whose requirements take and return existentials of protocols
    /// declared in Objective-C: a platform one (<c>NSCopying</c>) and a companion one
    /// (<c>Kit.Requesting</c>, projected as <c>Kit.IRequesting</c>).
    /// </summary>
    private static string EmitObjCExistentialProxy()
    {
        var (db, protocolDecl) = BuildObjCExistentialSource();
        var output = new StringWriter();
        new ProtocolProxyEmitter(db, NullLogger.Instance, "Kit").EmitProxyClass(new CSharpWriter(output), protocolDecl);
        return output.ToString();
    }

    /// <summary>The <c>Kit.Source</c> protocol <see cref="EmitObjCExistentialProxy"/> emits, and its database.</summary>
    private static (TypeDatabase Db, ProtocolDecl Source) BuildObjCExistentialSource()
    {
        const string module = "Kit";
        var db = ModuleProjectionFixtures.CreateTypeDatabase();
        var kit = new ModuleTypeDatabase(module, "/tmp/Kit.dylib");
        kit.RegisterType(SwiftTypeName.FromModuleQualifiedName($"{module}.Requesting"), new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName(module, "IRequesting"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{module}.Requesting"),
            MetadataAccessor = string.Empty,
            Flags = TypeRecordFlags.ObjCProtocol | TypeRecordFlags.ObjCNativeProtocol | TypeRecordFlags.ClassBound,
            Kind = TypeRecordKind.Protocol,
        });
        db.AddModuleDatabase(kit);

        var copying = Any(Imported("Foundation.NSCopying", "NSCopying"));
        var requesting = Any(new NamedTypeSpec($"{module}.Requesting") { Usr = "c:objc(pl)Requesting" });

        ArgumentDecl Arg(string name, TypeSpec spec) => new()
        {
            Name = name, PrivateName = name, SwiftTypeSpec = spec, IsInOut = false, IsGeneric = false,
            ParentDecl = null, ModuleDecl = null,
        };
        MethodDecl Method(string name, string mangled, TypeSpec returns, params ArgumentDecl[] args) => new()
        {
            Name = name,
            MangledName = mangled,
            MethodType = MethodType.Instance,
            IsConstructor = false,
            IsAsync = false,
            Throws = false,
            CSSignature = new List<ArgumentDecl> { Arg(string.Empty, returns) }.Concat(args).ToList(),
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            IsSynthesizedAccessor = false,
        };

        var protocolDecl = new ProtocolDecl
        {
            Name = "Source",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{module}.Source"),
            MangledName = "$s3Kit6SourceMp",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>
            {
                Method("takeOptional", "$s3Kit6SourceP12takeOptionalyySo9NSCopying_pSgF", TupleTypeSpec.Empty,
                    Arg("value", Optional(copying))),
                Method("makeCopying", "$s3Kit6SourceP11makeCopyingSo9NSCopying_pyF", copying),
                Method("makeRequesting", "$s3Kit6SourceP14makeRequestingSo10Requesting_pyF", requesting),
            },
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            AssociatedTypes = new List<AssociatedTypeDecl>(),
            HasSelfRequirement = false,
            ParentDecl = null,
            ModuleDecl = null,
        };

        return (db, protocolDecl);
    }

    #endregion

    #region Class conformances

    [Fact]
    public void DigesterConformance_WithClangUsr_IsAnObjCProtocolConformance()
    {
        var node = ConformanceNode("UIInteraction", "c:objc(pl)UIInteraction", mangled: "");
        Assert.True(SwiftABIParser.TryGetObjCProtocolConformance(node, out var conformance));
        Assert.Equal(new ObjCProtocolConformance("UIInteraction", "UIInteraction"), conformance);

        Assert.False(SwiftABIParser.TryGetObjCProtocolConformance(
            ConformanceNode("Hashable", "s:SH", mangled: "$sSH"), out _));
    }

    [Theory]
    // Digester form: Clang USR, bare printed name.
    [InlineData("UIInteraction", "UIInteraction", "global::UIKit.IUIInteraction")]
    // swiftinterface form: qualified name, no USR.
    [InlineData("Foundation.NSCopying", null, "global::Foundation.INSCopying")]
    public void ObjCConformance_ResolvesToPlatformInterface(string swiftName, string? raw, string expected)
    {
        using var surface = PlatformSurface();
        Assert.True(ExistentialHandler.TryGetObjCProtocolConformanceInterface(
            new ObjCProtocolConformance(swiftName, raw), "Kit", EmptyDatabase(), out var iface));
        Assert.Equal(expected, iface);
    }

    [Theory]
    // Every Objective-C-rooted class inherits NSObjectProtocol from NSObject.
    [InlineData("ObjectiveC.NSObjectProtocol", null)]
    [InlineData("NSObjectProtocol", "NSObject")]
    // A superclass in the clause never names an interface.
    [InlineData("ObjectiveC.NSObject", null)]
    // An unknown name stays out rather than guessing.
    [InlineData("ThirdKit.KitObserving", null)]
    public void ObjCConformance_NonInterfaceEntries_DoNotResolve(string swiftName, string? raw)
    {
        using var surface = PlatformSurface();
        Assert.False(ExistentialHandler.TryGetObjCProtocolConformanceInterface(
            new ObjCProtocolConformance(swiftName, raw), "Kit", EmptyDatabase(), out _));
    }

    [Fact]
    public void InterfaceClauseEntry_NamingASwiftProtocol_DoesNotResolve()
    {
        // A Swift protocol whose name the platform surface happens to carry as I{Name}: its
        // conformance is a Swift one, never the Objective-C interface.
        using var surface = Surface(("Foundation", "ISwiftShaped", AppleTypeSurfaceKind.Protocol));
        var db = new TypeDatabase();
        var foundation = new ModuleTypeDatabase("Foundation", "/System/Library/Frameworks/Foundation.framework/Foundation");
        foundation.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Foundation.SwiftShaped"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Foundation", "ISwiftShaped"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.SwiftShaped"),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Protocol,
            });
        db.AddModuleDatabase(foundation);

        Assert.False(ExistentialHandler.TryGetObjCProtocolConformanceInterface(
            new ObjCProtocolConformance("Foundation.SwiftShaped", null), "Kit", db, out _));
    }

    [Fact]
    public void Parser_RecordsObjCConformances_FromBothProducers_AndInventsNoSwiftProtocol()
    {
        // The digester lists `UIInteraction` with a Clang USR; the ABI descriptor omits
        // `NSCopying`, which only the interface's inheritance clause records.
        var classNode = Node("TypeDecl", "Thing", "$s10TestModule5ThingC", "Class");
        classNode.superclassUsr = "c:objc(cs)NSObject";
        classNode.superclassNames = new[] { "ObjectiveC.NSObject" };
        classNode.Conformances = new[] { ConformanceNode("UIInteraction", "c:objc(pl)UIInteraction", mangled: "") };

        var facts = SwiftInterfaceFacts.Empty with
        {
            ClassInheritedTypes = new Dictionary<string, List<string>>
            {
                ["Thing"] = new() { "ObjectiveC.NSObject", "Foundation.NSCopying", "UIKit.UIInteraction" },
            },
        };

        var thing = Assert.IsType<ClassDecl>(Assert.Single(Parse(classNode, facts).ModuleDecl.Types));

        Assert.Equal(
            new[]
            {
                new ObjCProtocolConformance("UIInteraction", "UIInteraction"),
                new ObjCProtocolConformance("Foundation.NSCopying", null),
            },
            thing.ObjCProtocolConformances);
        Assert.DoesNotContain(thing.Conformances, c => c.Protocol.Name == "UIInteraction");
    }

    [Fact]
    public void Parser_DropsDigesterConformancesInheritedFromTheSuperclass_WhenTheInterfaceWasRead()
    {
        // The digester lists every protocol a UIView subclass conforms to, NSCoding included; the
        // interface's clauses name only what the class declares. UIView's C# type already
        // implements the inherited ones, so listing them again would only be noise.
        Node ViewNode()
        {
            var node = Node("TypeDecl", "Canvas", "$s10TestModule6CanvasC", "Class");
            node.superclassUsr = "c:objc(cs)UIView";
            node.superclassNames = new[] { "UIKit.UIView" };
            node.Conformances = new[]
            {
                ConformanceNode("NSCoding", "c:objc(pl)NSCoding", mangled: ""),
                ConformanceNode("UIInteraction", "c:objc(pl)UIInteraction", mangled: ""),
            };
            return node;
        }

        var withInterface = SwiftInterfaceFacts.Empty with
        {
            ClassInheritedTypes = new Dictionary<string, List<string>>
            {
                ["Canvas"] = new() { "UIKit.UIView", "UIKit.UIInteraction" },
            },
        };
        var declared = Assert.IsType<ClassDecl>(Assert.Single(Parse(ViewNode(), withInterface).ModuleDecl.Types));
        Assert.Equal(new[] { new ObjCProtocolConformance("UIInteraction", "UIInteraction") }, declared.ObjCProtocolConformances);

        // Without an interface the digester's list is the only record, and is kept.
        var digesterOnly = Assert.IsType<ClassDecl>(Assert.Single(Parse(ViewNode(), SwiftInterfaceFacts.Empty).ModuleDecl.Types));
        Assert.Equal(2, digesterOnly.ObjCProtocolConformances.Count);
    }

    private static ModuleParsingResult Parse(Node typeNode, SwiftInterfaceFacts facts)
    {
        var root = new ABIRootNode
        {
            ABIRoot = new RootNode
            {
                Kind = "Root", Name = "Root", PrintedName = "Root",
                Children = new[] { Node("Import", "TestModule", "$s"), typeNode },
            },
        };
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, JsonConvert.SerializeObject(root));
            var constructor = typeof(DemanglingResults).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance,
                binder: null, new[] { typeof(IReduction[]), typeof(HashSet<string>) }, modifiers: null)!;
            var demangling = (DemanglingResults)constructor.Invoke(new object[] { System.Array.Empty<IReduction>(), new HashSet<string>() });
            return new SwiftABIParser(path, new TypeDatabase(), demangling, NullLogger<SwiftABIParser>.Instance, facts).ParseModule();
        }
        finally { File.Delete(path); }
    }

    private static Node ConformanceNode(string name, string usr, string mangled)
    {
        var node = Node("Conformance", name, mangled);
        node.usr = usr;
        return node;
    }

    private static Node Node(string kind, string name, string mangled, string declKind = "") => new()
    {
        Kind = kind, DeclKind = declKind, Name = name, PrintedName = name, MangledName = mangled,
        ModuleName = "TestModule", DeclAttributes = new[] { "AccessControl" }, @static = false,
        IsInternal = false, GenericSig = null, sugared_genericSig = null, throwing = false,
        AccessorKind = null, EnumRawTypeName = null, paramValueOwnership = null, hasDefaultArg = null,
        Children = System.Array.Empty<Node>(), Conformances = System.Array.Empty<Node>(), Accessors = System.Array.Empty<Node>(),
    };

    #endregion
}
