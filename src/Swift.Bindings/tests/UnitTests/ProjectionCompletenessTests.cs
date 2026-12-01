// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

// ═══════════════════════════════════════════════════════════════════════
// BX1: Projection Completeness Tests
// ═══════════════════════════════════════════════════════════════════════

#region Sub-task 1: Framework Dependency Type Resolution

public class FrameworkDependencyAbiPathTests
{
    [Fact]
    public void FrameworkDependencyInfo_DoesNotAssumeArtifactsOrAutoDetection()
    {
        var info = new FrameworkDependencyInfo
        {
            XCFrameworkPath = "/path/to/Dep.xcframework",
            ModuleName = "Dep",
        };

        Assert.Null(info.AbiJsonPath);
        Assert.Null(info.TbdPath);
        Assert.False(info.IsAutoDetected);
    }
}

#endregion

#region Sub-task 2: SwiftOptional Fallback for Unknown Apple Reference Types

public class OptionalAppleFallbackTests
{
    private readonly TypeProjectionFactory _factory = new();

    [Fact]
    public void OptionalProjection_UsesKnownTypesAndEligibleObjCFallbacks()
    {
        var cases = new (string Name, Type InnerType, string? PublicType)[]
        {
            ("Swift.String", typeof(StringProjection), null),
            ("CoreBluetooth.CBCentralManager", typeof(ObjCBridgedProjection), null),
            ("MapKit.MKMapView", typeof(ObjCBridgedProjection), null),
            ("UIKit.UIFont", typeof(ObjCBridgedProjection), "UIKit.UIFont?"),
            ("Foundation.NSAttributedString", typeof(ObjCBridgedProjection), "Foundation.NSAttributedString?"),
        };

        var context = CreateContext();
        Assert.All(cases, item =>
        {
            var (name, innerType, publicType) = item;
            var spec = new NamedTypeSpec("Swift.Optional", new NamedTypeSpec(name));
            var result = _factory.Project(spec, context);
            Assert.True(result is OptionalProjection projection && projection.InnerProjection.GetType() == innerType,
                $"{spec}: expected an optional with {innerType.Name}, got {result?.GetType().Name ?? "<null>"}");
            Assert.True(publicType is null || result!.PublicType == publicType,
                $"{spec}: expected {publicType}, got {result!.PublicType}");
        });
    }

    [Fact]
    public void OptionalProjection_RejectsIneligibleFallbacks()
    {
        NamedTypeSpec[] inners =
        [
            new("SomeType"),
            new("ThirdParty.SomeType"),
            new("WebKit.WKWebView", new NamedTypeSpec("τ_0_0")),
            new("StoreKit.Transaction"),
            new("Vision.RecognizedText"),
            new("UIKit.UIControl.State"),
        ];

        var context = CreateContext();
        Assert.All(inners, inner =>
        {
            var result = _factory.Project(new NamedTypeSpec("Swift.Optional", inner), context);
            Assert.True(result is null, $"{inner}: expected no fallback, got {result?.PublicType}");
        });
    }

    private static ProjectionContext CreateContext(ITypeDatabase? db = null)
    {
        return new ProjectionContext
        {
            TypeDatabase = db ?? new MinimalMockTypeDatabase()
        };
    }

    private class MinimalMockTypeDatabase : ITypeDatabase
    {
        public bool IsTypeProcessed(SwiftTypeName swiftTypeName) => false;
        public bool TryGetTypeRecord(SwiftTypeName swiftTypeName, [NotNullWhen(returnValue: true)] out TypeRecord? record)
        {
            record = null;
            return false;
        }
        public string GetLibraryPath(string moduleName) => "";
        public string? AsyncLibraryName => null;
        public void UpdateTypeRecord(SwiftTypeName name, TypeRecord record) { }
    }

    [Fact]
    public void CollectionProjection_UsesTheExpectedElementAndKeyFallback()
    {
        var cases = new (NamedTypeSpec Spec, string? PublicType)[]
        {
            (new("Swift.Array", new NamedTypeSpec("UIKit.UIImage")), "IReadOnlyList"),
            (new("Swift.Array", new NamedTypeSpec("AVFoundation.AVAsset")), "IReadOnlyList"),
            (new("Swift.Array", new NamedTypeSpec("StoreKit.Transaction")), null),
            (new("Swift.Array", new NamedTypeSpec("OtherModule.ImageService")), null),
            (new("Swift.Array", new NamedTypeSpec("Foundation.NSAttributedString.Key")), null),
            // An ObjC-looking prefix cannot justify bridging a known value type with ARC.
            (new("Swift.Array", new NamedTypeSpec("PassKit.PKPaymentNetwork")), null),
            (new("Swift.Set", new NamedTypeSpec("UIKit.UIImage")), "IReadOnlySet"),
            (new("Swift.Set", new NamedTypeSpec("Foundation.NSAttributedString.Key")), null),
            (new("Swift.Dictionary", new NamedTypeSpec("Swift.String"), new NamedTypeSpec("UIKit.UIImage")), "IReadOnlyDictionary"),
            (new("Swift.Dictionary", new NamedTypeSpec("PassKit.PKPaymentNetwork"), new NamedTypeSpec("Swift.String")), null),
        };

        var context = CreateContext();
        Assert.All(cases, item =>
        {
            var (spec, expected) = item;
            var result = _factory.Project(spec, context);
            Assert.True(expected is null ? result is null : result?.PublicType.Contains(expected) == true,
                $"{spec}: expected {expected ?? "no projection"}, got {result?.PublicType ?? "<null>"}");
        });
    }

    [Theory]
    [InlineData("UIKit.UIApplication.LaunchOptionsKey")]
    [InlineData("UIKit.UIApplication.OpenURLOptionsKey")]
    public async Task Project_DictionaryKeyedByRegisteredUIKitOptionKey_ReturnsDictionaryProjection(string keyType)
    {
        // The null-returning cases above run against a type database with no records, so what they
        // pin is the heuristic element fallback — and that fallback excludes nested names by design
        // (a nested name is as likely to be a value type as a class). A nested key type is therefore
        // reachable only through an explicit record; this asserts the record path does reach it, so
        // the sibling nulls stay a statement about the heuristic rather than about nestedness.
        var typeDatabase = new TypeDatabase();
        await typeDatabase.LoadModuleDatabaseFromFile(
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Swift", "SwiftDatabase.xml"));
        await typeDatabase.LoadModuleDatabaseFromFile(
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Swift", "UIKitDatabase.xml"));

        var dict = new NamedTypeSpec(
            "Swift.Dictionary", new NamedTypeSpec(keyType), new NamedTypeSpec("Swift.String"));

        var projection = _factory.Project(dict, CreateContext(typeDatabase));

        Assert.NotNull(projection);
        Assert.Contains("IReadOnlyDictionary", projection!.PublicType);
        Assert.Contains("Foundation.NSString", projection.PublicType);
    }

}

#endregion

#region Sub-task 3: Collection Projection in Async Contexts

public class AsyncCollectionProjectionTests
{
    [Fact]
    public void AsyncWrapper_ArrayIntReturn_ProjectsOpaquePointerAndFreesIt()
    {
        var (csOutput, swiftOutput) = GenerateAsyncMethodWithCollectionReturn("Swift.Array", "Swift.Int");

        Assert.Contains("MarshalFromSwift<SwiftArray<", csOutput);
        Assert.DoesNotContain("MarshalFromSwift<IReadOnlyList", csOutput);
        Assert.Contains(".AsProjected(", csOutput);
        Assert.Contains("OpaquePointer", swiftOutput);
        Assert.Contains("SBW_Free(resultPtr)", csOutput);
    }

    [Fact]
    public void AsyncWrapper_DictionaryReturn_UsesMarshalFromSwiftWithSwiftDictionary()
    {
        var (csOutput, _) = GenerateAsyncMethodWithCollectionReturn(
            "Swift.Dictionary", "Swift.String", "Swift.Int");

        Assert.Contains("MarshalFromSwift<SwiftDictionary<", csOutput);
        Assert.DoesNotContain("MarshalFromSwift<IReadOnlyDictionary", csOutput);
    }

    [Fact]
    public void AsyncWrapper_SetReturn_UsesMarshalFromSwiftWithSwiftSet()
    {
        var (csOutput, _) = GenerateAsyncMethodWithCollectionReturn("Swift.Set", "Swift.Int");

        Assert.Contains("MarshalFromSwift<SwiftSet<", csOutput);
        Assert.DoesNotContain("MarshalFromSwift<IReadOnlySet", csOutput);
    }

    /// <summary>
    /// Generates C# and Swift output for an async method returning a collection type.
    /// </summary>
    private static (string csOutput, string swiftOutput) GenerateAsyncMethodWithCollectionReturn(
        string containerType, string elementType, string? secondElementType = null)
    {
        var moduleDecl = new ModuleDecl
        {
            Name = "TestModule",
            Dependencies = new List<string>(),
            Types = new List<TypeDecl>(),
            Methods = new List<MethodDecl>(),
            Properties = new List<PropertyDecl>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        var parentDecl = new ClassDecl
        {
            Name = "Pipeline",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Pipeline"),
            MangledName = "$s10TestModule8PipelineCN",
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
        parentDecl.Properties.Add(new PropertyDecl
        {
            Name = "shared",
            IsStatic = true,
            HasStorage = true,
            SwiftTypeSpec = new NamedTypeSpec("TestModule.Pipeline"),
            Accessors = new List<AccessorDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        });
        moduleDecl.Types.Add(parentDecl);

        // Build the collection TypeSpec
        TypeSpec returnTypeSpec;
        if (secondElementType != null)
        {
            // Dictionary<K, V>
            returnTypeSpec = new NamedTypeSpec(containerType,
                new NamedTypeSpec(elementType), new NamedTypeSpec(secondElementType));
        }
        else
        {
            returnTypeSpec = new NamedTypeSpec(containerType,
                new NamedTypeSpec(elementType));
        }

        var csSignature = new List<ArgumentDecl>
        {
            new ArgumentDecl
            {
                SwiftTypeSpec = returnTypeSpec,
                Name = string.Empty,
                PrivateName = string.Empty,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = parentDecl,
                ModuleDecl = moduleDecl
            }
        };

        var methodDecl = new MethodDecl
        {
            Name = "fetchCollection",
            MangledName = "$s10TestModule8PipelineC15fetchCollectionSaySiGyYaKF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = csSignature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = true,
            IsSynthesizedAccessor = false
        };

        var typeDatabase = new TypeDatabase();
        typeDatabase.LoadModuleDatabaseFromFile(
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Swift", "SwiftDatabase.xml")).Wait();
        typeDatabase.LoadModuleDatabaseFromFile(
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Swift", "FoundationDatabase.xml")).Wait();

        var module = new ModuleTypeDatabase("TestModule", "/fake/path");
        module.RegisterType(
            parentDecl.SwiftTypeName,
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Pipeline"),
                SwiftTypeName = parentDecl.SwiftTypeName,
                MetadataAccessor = "$s10TestModule8PipelineCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        typeDatabase.AddModuleDatabase(module);

        var csStringWriter = new StringWriter();
        var swiftStringWriter = new StringWriter();
        var csWriter = new CSharpWriter(csStringWriter);
        var swiftWriter = new SwiftWriter(swiftStringWriter);

        var loggerFactory = new NullLoggerFactory();
        var conductor = new Conductor(loggerFactory);

        var handler = new MethodHandler(new NullLogger<MethodHandler>());
        var env = handler.Marshal(methodDecl, typeDatabase);

        handler.Emit(csWriter, swiftWriter, env, conductor, TypeHandlerContext.Empty);

        return (csStringWriter.ToString(), swiftStringWriter.ToString());
    }

}

#endregion
