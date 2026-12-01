// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Covers the skip-detail enrichment that names the dependency-module Apple type a member could
/// not be bound against, plus the signature walk it is built on.
/// </summary>
public class UnresolvedAppleTypesTests
{
    private static TypeDatabase CreateDatabase()
    {
        var database = new TypeDatabase();
        database.AddModuleDatabase(new ModuleTypeDatabase("MyKit", "/fake/path"));
        return database;
    }

    private static void Register(TypeDatabase database, string moduleQualifiedName)
    {
        var swiftTypeName = SwiftTypeName.FromModuleQualifiedName(moduleQualifiedName);
        database.AddOutOfModuleTypes(new[]
        {
            (swiftTypeName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(
                    "Ns", swiftTypeName.Name),
                SwiftTypeName = swiftTypeName,
                MetadataAccessor = string.Empty,
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            })
        });
    }

    [Fact]
    public void Find_ReportsOnlyUnresolvedExternalAppleTypesAndSeesNewRegistrations()
    {
        var database = CreateDatabase();
        TypeSpec?[] references =
        [
            new NamedTypeSpec("Swift.Array", new NamedTypeSpec("CoreGraphics.CGImage")),
            new NamedTypeSpec("UIKit.UIView"),
            new NamedTypeSpec("MyKit.Widget"),
            new NamedTypeSpec("FixtureDependency.Session"),
        ];

        Assert.Equal(new[] { "CoreGraphics.CGImage" }, UnresolvedAppleTypes.Find(references, database, "MyKit"));
        Register(database, "CoreGraphics.CGImage");
        Assert.Empty(UnresolvedAppleTypes.Find(references, database, "MyKit"));
    }

    [Fact]
    public void Find_DeDupesAndOrdersDeterministically()
    {
        var database = CreateDatabase();

        var unresolved = UnresolvedAppleTypes.Find(
            new TypeSpec?[]
            {
                new NamedTypeSpec("CoreMedia.CMSampleBuffer"),
                new NamedTypeSpec("CoreGraphics.CGImage"),
                new NamedTypeSpec("CoreMedia.CMSampleBuffer"),
            },
            database, "MyKit");

        Assert.Equal(new[] { "CoreGraphics.CGImage", "CoreMedia.CMSampleBuffer" }, unresolved);
    }

    [Fact]
    public void DescribeSuffix_NothingUnresolved_IsEmptySoTheDetailIsUnchanged()
    {
        var database = CreateDatabase();
        Register(database, "CoreGraphics.CGImage");

        var suffix = UnresolvedAppleTypes.DescribeSuffix(
            new TypeSpec?[] { new NamedTypeSpec("CoreGraphics.CGImage") }, database, "MyKit");

        Assert.Equal(string.Empty, suffix);
    }

    [Fact]
    public void DescribeSuffix_NamesEachUnresolvedType()
    {
        var database = CreateDatabase();

        var suffix = UnresolvedAppleTypes.DescribeSuffix(
            new TypeSpec?[]
            {
                new NamedTypeSpec("CoreGraphics.CGImage"),
                new NamedTypeSpec("CoreMedia.CMSampleBuffer"),
            },
            database, "MyKit");

        Assert.Contains("CoreGraphics.CGImage", suffix);
        Assert.Contains("CoreMedia.CMSampleBuffer", suffix);
    }

    [Fact]
    public void DescribeSuffix_OverAMethod_CoversTheReturnSlotAndEveryParameter()
    {
        var database = CreateDatabase();
        var methodDecl = new MethodDecl
        {
            Name = "render",
            MangledName = "$srender",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                // Index 0 is the return slot.
                new()
                {
                    Name = string.Empty, PrivateName = string.Empty,
                    SwiftTypeSpec = new NamedTypeSpec("CoreGraphics.CGImage"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null
                },
                new()
                {
                    Name = "into", PrivateName = "into",
                    SwiftTypeSpec = new NamedTypeSpec("CoreMedia.CMSampleBuffer"),
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null, ModuleDecl = null,
            Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        };

        var suffix = UnresolvedAppleTypes.DescribeSuffix(methodDecl, database, "MyKit");

        Assert.Contains("CoreGraphics.CGImage", suffix);
        Assert.Contains("CoreMedia.CMSampleBuffer", suffix);
    }

    [Fact]
    public void CollectNominalTypeNames_WalksTupleAndClosureSlotsAndQualifiesNestedNames()
    {
        var nested = new NamedTypeSpec("AVFoundation.AVCaptureSession") { InnerType = new NamedTypeSpec("Preset") };
        var arguments = new TupleTypeSpec(new TypeSpec[]
        {
            new NamedTypeSpec("UIKit.UIView"),
            nested,
            new NamedTypeSpec("T"),
        });
        var closure = new ClosureTypeSpec(arguments, new NamedTypeSpec("Foundation.NSDate"));
        var names = new HashSet<string>();

        TypeSpecHelpers.CollectNominalTypeNames(closure, names);

        Assert.Equal(new HashSet<string>
        {
            "UIKit.UIView",
            "Foundation.NSDate",
            "AVFoundation.AVCaptureSession.Preset",
        }, names);
    }

}
