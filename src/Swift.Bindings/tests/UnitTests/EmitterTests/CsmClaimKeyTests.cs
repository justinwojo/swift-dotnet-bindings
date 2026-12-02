// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Claim keys and member names of the concrete-specialization lanes. A claim key built from a C#
/// spelling lets two distinct Swift members share one key (the second is silently dropped) or
/// gives one C# overload two keys (both emit, CS0111). Each lane's key is pinned here on the
/// Swift identity, and each lane's naming on <see cref="OverloadNameDisambiguator"/> (no numeric
/// suffix).
/// </summary>
public class CsmClaimKeyTests
{
    // ---- Route C (key-path bag) specializations ----------------------------------------------

    [Fact]
    public void RouteC_SiblingsClosingToOneCSharpOverload_AreNamedApartWithoutNumbers()
    {
        // sort(by:ascending:), sort(using:ascending:), sort(by:descending:): each closes to
        // Sort(KeyPath<Bag, V>, bool) for every Value type of the bag. Before the fix the second
        // was dropped silently and the third emitted a duplicate Sort overload.
        var parent = BuildParent();
        var byAscending = BuildSort(parent, "by", "ascending", "$sRequest4sort2by9ascending");
        var usingAscending = BuildSort(parent, "using", "ascending", "$sRequest4sort5using9ascending");
        var byDescending = BuildSort(parent, "by", "descending", "$sRequest4sort2by10descending");

        var names = KeyPathBagValueSpecializationEmitter.ResolveOverloadNames(
            new[] { Shape(byAscending, parent), Shape(usingAscending, parent), Shape(byDescending, parent) },
            new TypeDatabase());

        string Name(MethodDecl m) => NameProvider.ToPascalCase(names[m].NameInput ?? m.Name);
        Assert.All(names.Values, a => Assert.False(a.IsRefused));
        Assert.Equal("Sort", Name(byAscending));
        var emitted = new[] { Name(byAscending), Name(usingAscending), Name(byDescending) };
        Assert.Equal(3, emitted.Distinct().Count());
        Assert.DoesNotContain(emitted, n => char.IsDigit(n[^1]));
    }

    [Fact]
    public void RouteC_ALoneMember_KeepsItsSwiftName()
    {
        var parent = BuildParent();
        var sort = BuildSort(parent, "by", "ascending", "$sRequest4sort2by9ascending");
        var names = KeyPathBagValueSpecializationEmitter.ResolveOverloadNames(
            new[] { Shape(sort, parent) }, new TypeDatabase());
        // An uncontested member is not in the assignments: it keeps its natural name.
        Assert.False(names.ContainsKey(sort));
    }

    [Fact]
    public void RouteC_ClaimKey_IsTheSwiftMember_NotItsCSharpSpelling()
    {
        var parent = BuildParent();
        var by = BuildSort(parent, "by", "ascending", "$sRequest4sort2by9ascending");
        var usingLabel = BuildSort(parent, "using", "ascending", "$sRequest4sort5using9ascending");
        var conformer = new ConcreteSpecializationEngine.ConcreteConformer("TestModule.Album", "global::TestModule.Album");
        var variants = new[] { "Swift.String" };

        // Same base name, same Value type, same C# parameter types: two Swift members, two keys.
        Assert.NotEqual(
            KeyPathBagValueSpecializationEmitter.SwiftSpecializationClaimKey("TestModule.Request", conformer, by, variants),
            KeyPathBagValueSpecializationEmitter.SwiftSpecializationClaimKey("TestModule.Request", conformer, usingLabel, variants));
    }

    [Fact]
    public void RouteC_ASiblingThatCannotEmit_DoesNotTakeTheBareName()
    {
        // A throwing sort(by:ascending:) is never routed, so the nonthrowing sort(from:ascending:)
        // declared after it still emits as Sort, as it did before siblings were named apart.
        var parent = BuildParent();
        var throwing = BuildSort(parent, "by", "ascending", "$sRequest4sort2by9ascending") with { Throws = true };
        var from = BuildSort(parent, "from", "ascending", "$sRequest4sort4from9ascending");

        var names = KeyPathBagValueSpecializationEmitter.ResolveOverloadNames(
            new[] { Shape(throwing, parent), Shape(from, parent) }, new TypeDatabase());

        Assert.False(names.ContainsKey(throwing));
        Assert.False(names.ContainsKey(from));
    }

    // ---- Key-path init factories -------------------------------------------------------------

    [Fact]
    public void InitFactory_StringAndOptionalString_ShareOneCSharpOverload()
    {
        // C# erases the nullable annotation of a reference type, so KeyPath<C, string> and
        // KeyPath<C, string?> are one overload. The old claim keyed on the projected spelling
        // ("string" vs "string?") and emitted both factories (CS0111).
        var plain = new StringProjection();
        var optional = new OptionalProjection(new StringProjection());
        Assert.NotEqual(plain.PublicType, optional.PublicType);
        Assert.Equal(
            KeyPathBagValueSpecializationEmitter.NormalizeCsOverloadKey(plain),
            KeyPathBagValueSpecializationEmitter.NormalizeCsOverloadKey(optional));

        var key = KeyPathBagValueSpecializationEmitter.NormalizeCsOverloadKey(plain);
        // Two String properties share one factory.
        Assert.Empty(ConformerKeyPathInitFactoryEmitter.ContestedValueOverloads(
            new[] { (key, "Swift.String"), (key, "Swift.String"), ("nint", "Swift.Int") }));
        // A String and a String? property: the one C# overload binds both key paths, so a factory
        // closed over either Value type would reinterpret the other's. Neither owns it.
        Assert.Equal(new[] { key }, ConformerKeyPathInitFactoryEmitter.ContestedValueOverloads(
            new[] { (key, "Swift.String"), (key, "Swift.Optional<Swift.String>"), ("nint", "Swift.Int") }));
    }

    [Fact]
    public void InitFactory_TypedEnumAndItsOptional_AreTwoCSharpOverloads()
    {
        // An Apple typed enum is a C# enum, so its optional is Nullable<T>: a distinct overload,
        // not one the two Value types contend for.
        var typedEnum = new ObjCBridgeableProjection("Foundation.NSString", new AppleTypedEnumAdapter("AVFoundation.AVFileType", "Foundation.NSString"));
        var optional = new OptionalProjection(typedEnum);
        Assert.NotEqual(
            KeyPathBagValueSpecializationEmitter.NormalizeCsOverloadKey(typedEnum),
            KeyPathBagValueSpecializationEmitter.NormalizeCsOverloadKey(optional));
    }

    // ---- Method-generic async specializations ------------------------------------------------

    [Fact]
    public void AsyncClaimKey_NamesTheDeclaringType()
    {
        // The module-wide async claim was keyed on the method name and parameter types alone, so
        // CsmAsyncSiblingMirror.load(by:) was refused as a duplicate of CsmAsyncSiblingStore.load(by:).
        var store = BuildParent("Store");
        var mirror = BuildParent("Mirror");
        var storeLoad = BuildSort(store, "by", "ascending", "$sStore4load");
        var mirrorLoad = BuildSort(mirror, "by", "ascending", "$sMirror4load");
        var pairing = System.Array.Empty<(ConcreteSpecializationEngine.SpecializableParam, ConcreteSpecializationEngine.ConcreteConformer)>();

        Assert.NotEqual(
            ConcreteProtocolSpecializationEmitter.BuildAsyncSignatureKey(store, "LoadAsync", storeLoad, pairing, storeLoad.CSSignature),
            ConcreteProtocolSpecializationEmitter.BuildAsyncSignatureKey(mirror, "LoadAsync", mirrorLoad, pairing, mirrorLoad.CSSignature));
    }

    [Fact]
    public void AsyncClaimKey_StaticAndInstanceSiblingsShareIt()
    {
        // A static and an instance specialization on one type declaring LoadAsync(Conformer) are
        // one C# signature (C# does not overload on static), so they must contend for one key.
        var store = BuildParent("Store");
        var instance = BuildSort(store, "by", "ascending", "$sStore4load");
        var statik = BuildSort(store, "from", "ascending", "$sStore4loadZ") with { MethodType = MethodType.Static };
        var pairing = System.Array.Empty<(ConcreteSpecializationEngine.SpecializableParam, ConcreteSpecializationEngine.ConcreteConformer)>();

        Assert.Equal(
            ConcreteProtocolSpecializationEmitter.BuildAsyncSignatureKey(store, "LoadAsync", instance, pairing, instance.CSSignature),
            ConcreteProtocolSpecializationEmitter.BuildAsyncSignatureKey(store, "LoadAsync", statik, pairing, statik.CSSignature));
    }

    [Fact]
    public void AsyncMemberName_IsTheNameTheSpecializationDeclares()
    {
        // asyncLoadFrom(_:) declares LoadFromAsync, the name load(from:) takes when it is named
        // apart from load(by:), so the naming key must see the two as one C# name.
        var store = BuildParent("Store");
        var load = BuildSort(store, "from", "ascending", "$sStore4load") with { Name = "load", IsAsync = true };
        var asyncLoadFrom = BuildSort(store, "from", "ascending", "$sStore13asyncLoadFrom") with { Name = "asyncLoadFrom", IsAsync = true };

        Assert.Equal("LoadFromAsync", ConcreteProtocolSpecializationEmitter.AsyncMemberName(asyncLoadFrom, null));
        Assert.Equal("LoadFromAsync", ConcreteProtocolSpecializationEmitter.AsyncMemberName(load, "LoadFrom"));
        Assert.Equal("LoadAsync", ConcreteProtocolSpecializationEmitter.AsyncMemberName(load, null));
    }

    [Fact]
    public void AsyncProjectedKey_ShapesTheRawName_AsEmissionDoes()
    {
        // ASYNC_LOAD_FROM keeps its prefix when emitted (the character after it is not upper
        // case), so it declares AsyncLoadFromAsync, never loadFrom's LoadFromAsync.
        var store = BuildParent("Store");
        var loadFrom = BuildSort(store, "by", "ascending", "$sStore8loadFrom") with { Name = "loadFrom", IsAsync = true };
        var shouty = BuildSort(store, "from", "ascending", "$sStore15ASYNC_LOAD_FROM") with { Name = "ASYNC_LOAD_FROM", IsAsync = true };

        Assert.StartsWith(ConcreteProtocolSpecializationEmitter.AsyncMemberName(shouty, null) + "(",
            ConcreteProtocolSpecializationEmitter.AsyncProjectedKey(shouty, shouty.Name, "K"));
        Assert.NotEqual(
            ConcreteProtocolSpecializationEmitter.AsyncProjectedKey(loadFrom, loadFrom.Name, "K"),
            ConcreteProtocolSpecializationEmitter.AsyncProjectedKey(shouty, shouty.Name, "K"));
    }

    // ---- Standard-library scalar conformers --------------------------------------------------

    [Theory]
    [InlineData("Swift.Int", "nint")]
    [InlineData("Swift.UInt", "nuint")]
    [InlineData("Swift.Int32", "int")]
    [InlineData("Swift.Double", "double")]
    [InlineData("Swift.Float", "float")]
    public void StdlibScalarConformer_PassesByValueAsItsPrimitive(string swift, string cs)
        => Assert.Equal(cs, ConcreteProtocolSpecializationEmitter.GetStdlibScalarConformerCSharpTypeForTesting(swift));

    [Fact]
    public void StdlibScalarConformer_IsUsableOnlyWhenTheModuleDeclaredIt()
    {
        var foreign = new ConcreteSpecializationEngine.ConcreteConformer("Swift.Int", "nint");
        var declared = foreign with { IsModuleDeclaredStdlibScalar = true };
        var moduleType = new ConcreteSpecializationEngine.ConcreteConformer("TestModule.Album", "global::TestModule.Album");

        Assert.False(ConcreteSpecializationEngine.IsUsableConformerProjection(foreign));
        Assert.True(ConcreteSpecializationEngine.IsUsableConformerProjection(declared));
        Assert.True(ConcreteSpecializationEngine.IsUsableConformerProjection(moduleType));
        Assert.Contains("Swift.Int", ConcreteSpecializationEngine.StdlibScalarConformers);
        Assert.DoesNotContain("Swift.String", ConcreteSpecializationEngine.StdlibScalarConformers);
    }

    // ---- API manifest lanes ------------------------------------------------------------------

    [Fact]
    public void RecordSwiftDeclaration_WithAnEntrySymbol_ListsTheMemberInTheManifest()
    {
        var context = new ModuleEmissionContext();
        var parent = BuildParent();
        var method = BuildSort(parent, "by", "ascending", "$sRequest4sortSym");

        context.RecordSwiftDeclaration("Request.SortInt(int,bool)", method, null, forwardsTo: "nint,bool", entrySymbol: "SBW_forwarded");
        context.RecordSwiftDeclarationDescription("IFoo.Bar", "func bar()", entrySymbol: "$sBarSym");
        context.RecordSwiftDeclaration("Request.Unlisted()", method, null);

        Assert.Equal("SBW_forwarded", context.ApiManifestEntries["Request.SortInt(int,bool)"]);
        Assert.Equal("$sBarSym", context.ApiManifestEntries["IFoo.Bar"]);
        Assert.False(context.ApiManifestEntries.ContainsKey("Request.Unlisted()"));
    }

    [Fact]
    public void SurfaceCheck_ReadsTheBridgeCSharpBesideTheModulesOwn()
    {
        // SwiftUI session members are listed in the manifest but written to {ns}.SwiftUIBridge.cs.
        var context = new ModuleEmissionContext();
        context.RecordSwiftDeclarationDescription("DemoViewSession.SetOpacity(double?)", "type Demo.View (modifier)", entrySymbol: "SBW_Demo_View_SetOpacity");
        const string moduleText = "public sealed class Other { public void Unrelated() { } }";

        Assert.Throws<ApiSurfaceReconciliationException>(() => ApiSurfaceReconciler.Verify("Demo", context, moduleText));

        context.RecordSupplementaryCSharp("public sealed class DemoViewSession { public void SetOpacity(double? value) { } }");
        ApiSurfaceReconciler.Verify("Demo", context, moduleText);
    }

    [Fact]
    public void RequirementEntrySymbol_IsTheRequirementsOwnSymbol()
    {
        var parent = BuildParent();
        var method = BuildSort(parent, "by", "ascending", "$sRequirementSym");
        Assert.Equal("$sRequirementSym", ModuleEmissionContext.RequirementEntrySymbol(method));
        Assert.Null(ModuleEmissionContext.RequirementEntrySymbol(method with { MangledName = "" }));
    }

    // ---- Builders ----------------------------------------------------------------------------

    private static (MethodDecl, RouteCSortShapeEligibility.RouteCSortShape) Shape(MethodDecl m, StructDecl parent)
    {
        Assert.True(RouteCSortShapeEligibility.IsRouteCSortShapeEligible(m, parent, out var shape));
        return (m, shape!);
    }

    private static StructDecl BuildParent(string name = "Request")
    {
        var item = new GenericArgumentDecl(
            "τ_0_0", "Item",
            new List<GenericParameterConformance>
            {
                new(new[] { "τ_0_0" }, SwiftTypeName.FromModuleQualifiedName("TestModule.Filterable"), ConformanceKind.Protocol),
            },
            new List<GenericParameterConformance>());
        return new StructDecl
        {
            Name = name,
            MangledName = $"$s{name}",
            ModuleDecl = null,
            ParentDecl = null,
            GenericParameters = new List<GenericArgumentDecl> { item },
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Conformances = new List<TypeConformance>(),
            IsFrozen = true,
            MetadataAccessor = $"$s{name}Ma",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
        };
    }

    private static MethodDecl BuildSort(StructDecl parent, string keyPathLabel, string flagLabel, string mangled)
    {
        var keyPath = new NamedTypeSpec("Swift.KeyPath");
        keyPath.GenericParameters.Add(new AssociatedTypeReferenceSpec("τ_0_0", "SortBag"));
        keyPath.GenericParameters.Add(new NamedTypeSpec("τ_1_0"));
        ArgumentDecl Arg(TypeSpec spec, string name, bool generic) => new()
        {
            SwiftTypeSpec = spec, Name = name, PrivateName = name,
            IsInOut = false, IsGeneric = generic, ParentDecl = null, ModuleDecl = null,
        };
        var method = new MethodDecl
        {
            Name = "sort",
            MangledName = mangled,
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                Arg(TupleTypeSpec.Empty, string.Empty, false),
                Arg(keyPath, keyPathLabel, true),
                Arg(new NamedTypeSpec("Swift.Bool"), flagLabel, false),
            },
            GenericParameters = new List<GenericArgumentDecl>
            {
                new("τ_1_0", "V", new List<GenericParameterConformance>(), new List<GenericParameterConformance>()),
            },
            ParentDecl = parent,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsMutating = false,
            IsSynthesizedAccessor = false,
        };
        parent.Methods.Add(method);
        return method;
    }
}
