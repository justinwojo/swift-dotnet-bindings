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

        Assert.Equal("LoadFromAsync", ConcreteProtocolSpecializationEmitter.AsyncMemberName(asyncLoadFrom, null, null));
        Assert.Equal("LoadFromAsync", ConcreteProtocolSpecializationEmitter.AsyncMemberName(load, "LoadFrom", null));
        Assert.Equal("LoadAsync", ConcreteProtocolSpecializationEmitter.AsyncMemberName(load, null, null));
    }

    [Fact]
    public void AsyncProjectedKey_ShapesTheRawName_AsEmissionDoes()
    {
        // ASYNC_LOAD_FROM keeps its prefix when emitted (the character after it is not upper
        // case), so it declares AsyncLoadFromAsync, never loadFrom's LoadFromAsync.
        var store = BuildParent("Store");
        var loadFrom = BuildSort(store, "by", "ascending", "$sStore8loadFrom") with { Name = "loadFrom", IsAsync = true };
        var shouty = BuildSort(store, "from", "ascending", "$sStore15ASYNC_LOAD_FROM") with { Name = "ASYNC_LOAD_FROM", IsAsync = true };

        Assert.StartsWith(ConcreteProtocolSpecializationEmitter.AsyncMemberName(shouty, null, null) + "(",
            ConcreteProtocolSpecializationEmitter.AsyncProjectedKey(shouty, shouty.Name, "K", null));
        Assert.NotEqual(
            ConcreteProtocolSpecializationEmitter.AsyncProjectedKey(loadFrom, loadFrom.Name, "K", null),
            ConcreteProtocolSpecializationEmitter.AsyncProjectedKey(shouty, shouty.Name, "K", null));
    }

    // ---- Shared method naming -----------------------------------------------------------------

    [Fact]
    public void CsmMethodName_IsTheSharedMethodName_WithTheFormerNameKeptForAForwarder()
    {
        // dispose(_:) is DisposeSwift wherever the shared naming function names it (the generic
        // method, its trim overloads); its specializations emitted it as Dispose before.
        var store = BuildParent("Store");
        var dispose = BuildSort(store, "by", "ascending", "$sStore7dispose") with { Name = "dispose" };
        store.Methods[^1] = dispose;

        var (name, legacy) = ConcreteProtocolSpecializationEmitter.CsmMethodNames(
            dispose, store, dispose.Name, new HashSet<string>(), isExtension: false);

        Assert.Equal(NameProvider.GetPublicMethodName(PublicMethodNameContext.ForMethod(dispose, new HashSet<string>())), name);
        Assert.Equal("DisposeSwift", name);
        Assert.Equal("Dispose", legacy);
    }

    [Fact]
    public void CsmMethodName_AGetterShapedMember_TakesTheGetPrefixItsGenericMethodHas()
    {
        var store = BuildParent("Store");
        var total = BuildNullary(store, "total", "$sStore5total");

        var (name, legacy) = ConcreteProtocolSpecializationEmitter.CsmMethodNames(
            total, store, total.Name, new HashSet<string>(), isExtension: false);

        Assert.Equal("GetTotal", name);
        Assert.Equal("Total", legacy);
    }

    [Fact]
    public void CsmMethodName_YieldsTheSharedNameToAMethodSpelledThatWay()
    {
        // disposeSwift(by:ascending:) owns DisposeSwift with two parameters, so
        // dispose(by:ascending:)'s specialization keeps Dispose.
        var store = BuildParent("Store");
        var dispose = BuildSort(store, "by", "ascending", "$sStore7dispose") with { Name = "dispose" };
        store.Methods[^1] = dispose;
        var disposeSwift = BuildSort(store, "by", "ascending", "$sStore12disposeSwift") with { Name = "disposeSwift" };
        store.Methods[^1] = disposeSwift;

        var (name, legacy) = ConcreteProtocolSpecializationEmitter.CsmMethodNames(
            dispose, store, dispose.Name, new HashSet<string>(), isExtension: false);

        Assert.Equal("Dispose", name);
        Assert.Null(legacy);
    }

    [Fact]
    public void CsmMethodName_AMethodOfAnotherParameterCountSpelledTheSharedName_DoesNotKeepItFromTheSpecialization()
    {
        // disposeSwift() declares DisposeSwift() with no parameters; C# overloads it with the
        // two-parameter DisposeSwift the specialization of dispose(by:ascending:) declares.
        var store = BuildParent("Store");
        var dispose = BuildSort(store, "by", "ascending", "$sStore7dispose") with { Name = "dispose" };
        store.Methods[^1] = dispose;
        BuildNullary(store, "disposeSwift", "$sStore12disposeSwift");

        var (name, legacy) = ConcreteProtocolSpecializationEmitter.CsmMethodNames(
            dispose, store, dispose.Name, new HashSet<string>(), isExtension: false);

        Assert.Equal("DisposeSwift", name);
        Assert.Equal("Dispose", legacy);
    }

    [Fact]
    public void CsmMethodName_TheFormerName_IsTheOneMovedOffAProperty()
    {
        // A property spelled Total moved the specialization's own name to TotalMethod before; that
        // is the name its forwarder keeps.
        var store = BuildParent("Store");
        var total = BuildNullary(store, "total", "$sStore5total");
        var siblings = new HashSet<string> { "Total" };

        Assert.True(ConcreteProtocolSpecializationEmitter.LegacyNameHeldByAnotherMember(total, store, "Total", siblings));
        var (name, legacy) = ConcreteProtocolSpecializationEmitter.CsmMethodNames(total, store, total.Name, siblings, isExtension: false);
        Assert.Equal(NameProvider.GetPublicMethodName(PublicMethodNameContext.ForMethod(total, siblings)), name);
        Assert.Equal("TotalMethod", legacy);
    }

    [Fact]
    public void CsmMethodName_NeverForwardsFromANameAnotherMethodOfItsArityOwns()
    {
        // dispose(using:ascending:) is also Dispose with two parameters, so dispose(by:ascending:)'s
        // specialization gives up its former name rather than forward under a name and arity
        // another Swift declaration declares.
        var store = BuildParent("Store");
        var by = BuildSort(store, "by", "ascending", "$sStore7dispose2by") with { Name = "dispose" };
        store.Methods[^1] = by;
        var usingLabel = BuildSort(store, "using", "ascending", "$sStore7dispose5using") with { Name = "dispose" };
        store.Methods[^1] = usingLabel;

        var (name, legacy) = ConcreteProtocolSpecializationEmitter.CsmMethodNames(by, store, by.Name, new HashSet<string>(), isExtension: false);
        Assert.Equal("DisposeSwift", name);
        Assert.Null(legacy);
    }

    [Fact]
    public void CsmMethodName_AnOverloadOfAnotherArity_DoesNotHoldTheFormerName()
    {
        // total() declared Total beside total(by:ascending:)'s Total before; they cannot collide, so
        // the nullary specialization keeps Total as its forwarder.
        var store = BuildParent("Store");
        var total = BuildNullary(store, "total", "$sStore5total");
        var sorted = BuildSort(store, "by", "ascending", "$sStore5total2by") with { Name = "total" };
        store.Methods[^1] = sorted;

        var (name, legacy) = ConcreteProtocolSpecializationEmitter.CsmMethodNames(total, store, total.Name, new HashSet<string>(), isExtension: false);
        Assert.Equal("GetTotal", name);
        Assert.Equal("Total", legacy);
    }

    [Fact]
    public void CsmMethodName_AMethodOutsideThePublicInterface_HoldsNoName()
    {
        // An SPI or module-internal disposeSwift(by:ascending:) is never emitted, so it does not
        // keep DisposeSwift from dispose(by:ascending:)'s specialization.
        foreach (var hidden in new System.Action<MethodDecl>[] { m => m.IsSpiProtected = true, m => m.IsModuleInternal = true })
        {
            var store = BuildParent("Store");
            var dispose = BuildSort(store, "by", "ascending", "$sStore7dispose") with { Name = "dispose" };
            store.Methods[^1] = dispose;
            var disposeSwift = BuildSort(store, "by", "ascending", "$sStore12disposeSwift") with { Name = "disposeSwift" };
            hidden(disposeSwift);
            store.Methods[^1] = disposeSwift;

            var (name, legacy) = ConcreteProtocolSpecializationEmitter.CsmMethodNames(
                dispose, store, dispose.Name, new HashSet<string>(), isExtension: false);

            Assert.Equal("DisposeSwift", name);
            Assert.Equal("Dispose", legacy);
        }
    }

    [Fact]
    public void LegacyName_AnAsyncSibling_HoldsOnlyTheAsyncNameItEmits()
    {
        // An async dispose(using:ascending:) declares DisposeSwiftAsync with a trailing
        // CancellationToken, so it never holds the synchronous specialization's former Dispose.
        var store = BuildParent("Store");
        var dispose = BuildSort(store, "by", "ascending", "$sStore7dispose2by") with { Name = "dispose" };
        store.Methods[^1] = dispose;
        var asyncDispose = BuildSort(store, "using", "ascending", "$sStore7dispose5using") with { Name = "dispose", IsAsync = true };
        store.Methods[^1] = asyncDispose;

        Assert.False(ConcreteProtocolSpecializationEmitter.LegacyNameHeldByAnotherMember(
            dispose, store, "Dispose", new HashSet<string>()));
        var (_, legacy) = ConcreteProtocolSpecializationEmitter.CsmMethodNames(dispose, store, dispose.Name, new HashSet<string>(), isExtension: false);
        Assert.Equal("Dispose", legacy);

        // An async specialization's former name is held by the async sibling that emits under it.
        var asyncLoad = BuildSort(store, "by", "ascending", "$sStore4load2by") with { Name = "load", IsAsync = true };
        store.Methods[^1] = asyncLoad;
        var asyncLoadSibling = BuildSort(store, "from", "ascending", "$sStore4load4from") with { Name = "load", IsAsync = true };
        store.Methods[^1] = asyncLoadSibling;
        Assert.True(ConcreteProtocolSpecializationEmitter.LegacyNameHeldByAnotherMember(
            asyncLoad, store, "LoadAsync", new HashSet<string>()));
        Assert.False(ConcreteProtocolSpecializationEmitter.LegacyNameHeldByAnotherMember(
            asyncLoad, store, "Load", new HashSet<string>()));

        // describeAsync(_:ascending:) declares DescribeAsync, never DescribeAsyncAsync, so it does
        // not hold the former name of describeAsync's specialization.
        var describe = BuildSort(store, "by", "ascending", "$sStore13describeAsync2by") with { Name = "describeAsync", IsAsync = true };
        store.Methods[^1] = describe;
        var describeSibling = BuildSort(store, "from", "ascending", "$sStore13describeAsync4from") with
        {
            Name = "describeAsync", IsAsync = true, GenericParameters = new List<GenericArgumentDecl>(),
        };
        store.Methods[^1] = describeSibling;
        Assert.False(ConcreteProtocolSpecializationEmitter.LegacyNameHeldByAnotherMember(
            describe, store, "DescribeAsyncAsync", new HashSet<string>()));
    }

    [Fact]
    public void SharedMethodName_TheInheritedNameRename_StepsOffAProperty()
    {
        // dispose(_:) takes DisposeSwift off the inherited Dispose(); a disposeSwift property owns
        // that name, so the method moves off it as off any property.
        var name = NameProvider.GetPublicMethodName(new PublicMethodNameContext(
            "dispose", false, false, new HashSet<string> { "DisposeSwift" }, false, null, 1, false));
        Assert.NotEqual("DisposeSwift", name);
        Assert.NotEqual("Dispose", name);
        Assert.Equal("DisposeSwift", NameProvider.GetPublicMethodName(new PublicMethodNameContext(
            "dispose", false, false, new HashSet<string>(), false, null, 1, false)));
    }

    // ---- Signature keys --------------------------------------------------------------------------

    [Theory]
    [InlineData("global::TestModule.Album", "Album")]
    [InlineData("TestModule.Album", "Album")]
    [InlineData("Album", "Album")]
    [InlineData("SwiftArray<global::TestModule.Album>", "SwiftArray<Album>")]
    [InlineData("OtherTestModule.Album", "OtherTestModule.Album")]
    [InlineData("Other.TestModule.Album", "Other.TestModule.Album")]
    [InlineData("global::Swift.Foundation.Data", "Swift.Foundation.Data")]
    public void SignatureKeyType_SpellsOneTypeOneWay(string spelled, string canonical)
        => Assert.Equal(canonical, ConcreteProtocolSpecializationEmitter.CanonicalSignatureKeyType(spelled, "TestModule"));

    [Fact]
    public void Seed_KeysAnOrdinaryParameterAsTheTypeItsMethodDeclares()
    {
        // dispose(with: Data) declares DisposeSwift(byte[]), the signature a [UInt8] specialization
        // of dispose<D: DataProtocol>(by:) declares too, so the seed must claim it under byte[].
        var store = BuildParent("Store");
        var dispose = BuildNullary(store, "dispose", "$sStore7dispose4with");
        dispose.CSSignature.Add(new ArgumentDecl
        {
            SwiftTypeSpec = new NamedTypeSpec("Foundation.Data"), Name = "with", PrivateName = "data",
            IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null,
        });

        var keys = ConcreteProtocolSpecializationEmitter.BuildCSharpSignatureKeysForNonGeneric(
            "DisposeSwift", dispose, new TypeDatabase()).ToList();

        Assert.Contains("DisposeSwift|byte[]", keys);
    }

    [Fact]
    public void Seed_KeysTheIntConvenienceOverloadBesideAnIntParameter()
    {
        // dispose(with: Int, count: Int) also declares DisposeSwift(int, int), which a specialization
        // over an Int32 conformer would declare again; the convenience overload converts every Int
        // parameter at once, so no mixed signature is seeded.
        var store = BuildParent("Store");
        var dispose = BuildNullary(store, "dispose", "$sStore7dispose4with");
        foreach (var label in new[] { "with", "count" })
        {
            dispose.CSSignature.Add(new ArgumentDecl
            {
                SwiftTypeSpec = new NamedTypeSpec("Swift.Int"), Name = label, PrivateName = label,
                IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null,
            });
        }

        var keys = ConcreteProtocolSpecializationEmitter.BuildCSharpSignatureKeysForNonGeneric(
            "DisposeSwift", dispose, new TypeDatabase()).ToList();

        Assert.Contains("DisposeSwift|int|int", keys);
        Assert.DoesNotContain("DisposeSwift|nint|int", keys);
        Assert.DoesNotContain("DisposeSwift|int|nint", keys);
    }

    [Fact]
    public void AsyncMemberName_MovesOffAPropertyOfTheParent()
    {
        // A property spelled LoadAsync owns that name; the async specialization of load(_:) takes
        // the name the shared method naming gives it, as the generic method does.
        var store = BuildParent("Store");
        var load = BuildSort(store, "from", "ascending", "$sStore4load") with { Name = "load", IsAsync = true };
        var siblings = new HashSet<string> { "LoadAsync" };

        var name = ConcreteProtocolSpecializationEmitter.AsyncMemberName(load, null, siblings);
        Assert.NotEqual("LoadAsync", name);
        Assert.Equal(NameProvider.GetPublicMethodName(PublicMethodNameContext.ForMethod(load, siblings)), name);
    }

    // ---- Standard-library scalar conformers --------------------------------------------------

    [Theory]
    [InlineData("Swift.Int", "nint")]
    [InlineData("Swift.UInt", "nuint")]
    [InlineData("Swift.Int32", "int")]
    [InlineData("Swift.Double", "double")]
    [InlineData("Swift.Float", "float")]
    [InlineData("Swift.Bool", "bool")]
    public void StdlibScalarConformer_PassesByValueAsItsPrimitive(string swift, string cs)
        => Assert.Equal(cs, ConcreteProtocolSpecializationEmitter.GetStdlibScalarConformerCSharpTypeForTesting(swift));

    [Fact]
    public void StdlibScalarConformer_IsUsableOnlyWhenTheModuleDeclaredIt()
    {
        var foreign = new ConcreteSpecializationEngine.ConcreteConformer("Swift.Int", "nint");
        var declared = foreign with { IsModuleDeclaredStdlibConformer = true };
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

    private static MethodDecl BuildNullary(StructDecl parent, string name, string mangled)
    {
        var method = new MethodDecl
        {
            Name = name,
            MangledName = mangled,
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"), Name = string.Empty, PrivateName = string.Empty,
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null,
                },
            },
            GenericParameters = new List<GenericArgumentDecl>(),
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
