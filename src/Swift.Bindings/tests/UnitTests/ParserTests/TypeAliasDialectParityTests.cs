// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// A type reached through a typealias, or spelled as an implicitly unwrapped optional, must parse to
/// the same spec in both ABI-dump dialects. The descriptor of a module compiled from source prints
/// every type desugared (<c>[M.Payload]</c>). A <c>swift-api-digester -dump-sdk</c> dump, which every
/// Apple-framework binding reads, prints the alias as written in every position, wrapping it in a
/// <c>TypeNameAlias</c> node whose child is the type it names (<c>[M.Outer.P]</c>), and prints a
/// nominal reached through an aliased qualifier as written (<c>M.OuterAlias.Nested</c>) while its USR
/// names the declaration. An alias has no type record, so a spec that kept the alias name projected
/// to a placeholder or skipped the member.
/// <para>
/// The node shapes below are the ones both tools print for the same Swift source:
/// <code>
/// public struct Payload { }
/// public final class Item { }
/// public struct Outer {
///   public typealias P = Payload
///   public typealias Inner = Nested
///   public struct Nested { }
///   public func list() -> [P]
///   public func dict() -> [String: P]
///   public func fn(_ cb: @escaping (P) -> P)
///   public func opt() -> P?
///   public func viaAlias() -> Outer.Inner
///   public var iuo: Item!
/// }
/// public typealias OuterAlias = Outer
/// public func nestedViaAlias() -> OuterAlias.Nested
/// public struct G&lt;T&gt; { public typealias W = [T]; public func w() -> W }
/// </code>
/// </para>
/// </summary>
public class TypeAliasDialectParityTests
{
    const string PayloadUsr = "s:1M7PayloadV";
    const string NestedUsr = "s:1M5OuterV6NestedV";

    private static Node Payload() => Nominal("Payload", "M.Payload", PayloadUsr);
    private static Node AliasP() => Alias("P", "M.Outer.P", Payload());

    public static IEnumerable<object[]> Shapes()
    {
        // Return type `[P]`.
        yield return Case("array element",
            dump: Nominal("Array", "[M.Outer.P]", "s:Sa", AliasP()),
            descriptor: Nominal("Array", "[M.Payload]", "s:Sa", Payload()),
            expected: "Swift.Array<M.Payload>");
        // Return type `[String: P]`.
        yield return Case("dictionary value",
            dump: Nominal("Dictionary", "[Swift.String : M.Outer.P]", "s:SD", Nominal("String", "Swift.String", "s:SS"), AliasP()),
            descriptor: Nominal("Dictionary", "[Swift.String : M.Payload]", "s:SD", Nominal("String", "Swift.String", "s:SS"), Payload()),
            expected: "Swift.Dictionary<Swift.String, M.Payload>");
        // Parameter `(P) -> P`: a function type's children are its result, then its parameter.
        yield return Case("function parameter and result",
            dump: Function("(M.Outer.P) -> M.Outer.P", AliasP(), AliasP()),
            descriptor: Function("(M.Payload) -> M.Payload", Payload(), Payload()),
            expected: "@escaping (M.Payload) -> M.Payload");
        // Return type `P?`.
        yield return Case("optional",
            dump: Nominal("Optional", "M.Outer.P?", "s:Sq", AliasP()),
            descriptor: Nominal("Optional", "M.Payload?", "s:Sq", Payload()),
            expected: "Swift.Optional<M.Payload>");
        // Return type `Outer.Inner`, an alias of a nested type.
        yield return Case("alias of a nested type",
            dump: Alias("Inner", "M.Outer.Inner", Nominal("Nested", "M.Outer.Nested", NestedUsr)),
            descriptor: Nominal("Nested", "M.Outer.Nested", NestedUsr),
            expected: "M.Outer.Nested");
        // Return type `OuterAlias.Nested`: no alias node, only an alias-qualified printed name.
        yield return Case("nominal reached through an aliased qualifier",
            dump: Nominal("Nested", "M.OuterAlias.Nested", NestedUsr),
            descriptor: Nominal("Nested", "M.Outer.Nested", NestedUsr),
            expected: "M.Outer.Nested");
        // The same, as a generic argument.
        yield return Case("aliased qualifier inside a generic argument",
            dump: Nominal("Array", "[M.OuterAlias.Nested]", "s:Sa", Nominal("Nested", "M.OuterAlias.Nested", NestedUsr)),
            descriptor: Nominal("Array", "[M.Outer.Nested]", "s:Sa", Nominal("Nested", "M.Outer.Nested", NestedUsr)),
            expected: "Swift.Array<M.Outer.Nested>");
        // `G<T>.w() -> W`, a generic struct's alias of `[T]`.
        yield return Case("alias inside a generic type",
            dump: Alias("W", "M.G<T>.W", Nominal("Array", "[T]", "s:Sa", Nominal("GenericTypeParam", "T", null))),
            descriptor: Nominal("Array", "[τ_0_0]", "s:Sa", Nominal("GenericTypeParam", "τ_0_0", null)),
            expected: null);
        // A tuple with an aliased element.
        yield return Case("tuple element",
            dump: Tuple("(M.Outer.P, Swift.Int)", AliasP(), Nominal("Int", "Swift.Int", "s:Si")),
            descriptor: Tuple("(M.Payload, Swift.Int)", Payload(), Nominal("Int", "Swift.Int", "s:Si")),
            expected: "(M.Payload, Swift.Int)");
        // An implicitly unwrapped optional: `-dump-sdk` prints `T!`, the descriptor `T?`.
        yield return Case("implicitly unwrapped optional",
            dump: Nominal("ImplicitlyUnwrappedOptional", "M.Item!", "s:Sq", Nominal("Item", "M.Item", "s:1M4ItemC")),
            descriptor: Nominal("ImplicitlyUnwrappedOptional", "M.Item?", "s:Sq", Nominal("Item", "M.Item", "s:1M4ItemC")),
            expected: "Swift.Optional<M.Item>");
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void BothDialectsParseToTheDesugaredType(string shape, Node dump, Node descriptor, string? expected)
    {
        var parser = CreateMinimalParser();

        var fromDump = parser.CreateTypeSpec(dump);
        var fromDescriptor = parser.CreateTypeSpec(descriptor);

        if (expected is not null)
            Assert.Equal((shape, expected), (shape, fromDescriptor.ToString()));
        // The two dialects spell a generic parameter differently (`T` / `τ_0_0`); everything else
        // must agree, including the implicitly-unwrapped marker.
        Assert.Equal((shape, Canonical(fromDescriptor)), (shape, Canonical(fromDump)));
        Assert.Equal((shape, fromDescriptor.IsImplicitlyUnwrappedOptional), (shape, fromDump.IsImplicitlyUnwrappedOptional));
    }

    [Fact]
    public void ImplicitlyUnwrappedOptional_IsSwiftOptionalInTheDumpDialect()
    {
        var spec = Assert.IsType<NamedTypeSpec>(CreateMinimalParser().CreateTypeSpec(
            Nominal("ImplicitlyUnwrappedOptional", "M.Item!", "s:Sq", Nominal("Item", "M.Item", "s:1M4ItemC"))));

        Assert.Equal("Swift.Optional", spec.Name);
        Assert.True(spec.IsImplicitlyUnwrappedOptional);
        Assert.Equal("M.Item", Assert.Single(spec.GenericParameters).ToString());
    }

    [Fact]
    public void ResolvedAlias_KeepsTheNominalUsr()
    {
        // The type database keys a nominal by its USR as well as its name; the alias node has none,
        // so the resolved spec must carry the child's.
        var spec = Assert.IsType<NamedTypeSpec>(CreateMinimalParser().CreateTypeSpec(
            Nominal("Array", "[M.Outer.P]", "s:Sa", AliasP())));

        var element = Assert.IsType<NamedTypeSpec>(Assert.Single(spec.GenericParameters));
        Assert.Equal("M.Payload", element.Name);
        Assert.Equal(PayloadUsr, element.Usr);
    }

    [Fact]
    public void MetatypeOfAGenericType_NeverTakesTheInstanceTypeAsAGenericArgument()
    {
        // `Box<T>.Type` has one child (the instance type `Box<T>`) and one printed generic argument
        // (`T`); matching them by position would rename T.
        var box = Nominal("Box", "M.Box<T>", "s:1M3BoxV", Nominal("GenericTypeParam", "T", null));
        var metatype = Nominal("Metatype", "M.Box<T>.Type", null, box);

        var spec = CreateMinimalParser().CreateTypeSpec(metatype);

        Assert.DoesNotContain("M.Box<M.Box", spec.ToString());
        Assert.Contains("<T>", spec.ToString());
    }

    [Fact]
    public async Task AnAliasTheTypeDatabaseModels_KeepsItsSpelling()
    {
        // A bundled database records `simd.simd_float3` (as Vector3), so the alias is a type the
        // projection already handles; resolving it to `Swift.SIMD3<Swift.Float>` would change how an
        // array of it projects.
        var database = new TypeDatabase();
        await database.LoadModuleDatabaseFromFile(Path.Combine(AppContext.BaseDirectory, "Swift", "SimdDatabase.xml"));
        var simd3 = Nominal("SIMD3", "Swift.SIMD3<Swift.Float>", "s:s5SIMD3V", Nominal("Float", "Swift.Float", "s:Sf"));

        var spec = CreateMinimalParser(database).CreateTypeSpec(
            Nominal("Array", "[simd.simd_float3]", "s:Sa", Alias("simd_float3", "simd.simd_float3", simd3)));

        Assert.Equal("Swift.Array<simd.simd_float3>", spec.ToString());
        // The same shape over an alias no database records still resolves.
        Assert.Equal("Swift.Array<M.Payload>", CreateMinimalParser(database).CreateTypeSpec(
            Nominal("Array", "[M.Outer.P]", "s:Sa", AliasP())).ToString());
    }

    [Theory]
    [InlineData("s:1M5OuterV6NestedV", "M.Outer.Nested")]
    [InlineData("s:1M7PayloadV", "M.Payload")]
    [InlineData("s:1M4ItemC", "M.Item")]
    [InlineData("s:6Module5OuterO5InnerC", "Module.Outer.Inner")]
    // Swift's word substitution: `OuterOuter` re-uses the word `Outer` by index.
    [InlineData("s:1M10OuterOuterV0A0V", "M.OuterOuter.Outer")]
    // A protocol, an alias and a malformed USR name no struct, class or enum.
    [InlineData("s:1M5ShapeP", null)]
    [InlineData("s:1M5OuterV1Pa", null)]
    [InlineData("s:1M5Outer", null)]
    [InlineData("c:objc(cs)NSObject", null)]
    public void CanonicalNominalName_DemanglesTheUsr(string usr, string? expected)
        => Assert.Equal(expected, SwiftABIParser.CanonicalNominalNameFromUsr(usr));

    private static string Canonical(TypeSpec spec) => spec.ToString().Replace("τ_0_0", "T");

    private static object[] Case(string shape, Node dump, Node descriptor, string? expected)
        => new object[] { shape, dump, descriptor, expected! };

    private static Node Nominal(string name, string printedName, string? usr, params Node[] children)
        => Make("TypeNominal", name, printedName, usr, children);

    private static Node Alias(string name, string printedName, Node underlying)
        => Make("TypeNameAlias", name, printedName, null, underlying);

    private static Node Function(string printedName, Node result, Node parameter)
        => Make("TypeFunc", "Function", printedName, null, result, parameter);

    private static Node Tuple(string printedName, params Node[] elements)
        => Make("TypeNominal", "Tuple", printedName, null, elements);

    private static Node Make(string kind, string name, string printedName, string? usr, params Node[] children) => new()
    {
        Kind = kind, DeclKind = "", Name = name, MangledName = "", PrintedName = printedName, ModuleName = "",
        usr = usr, DeclAttributes = Array.Empty<string>(), @static = null, IsInternal = null, GenericSig = null,
        sugared_genericSig = null, throwing = null, AccessorKind = null, EnumRawTypeName = null,
        paramValueOwnership = null, hasDefaultArg = null, Children = children,
        Conformances = Enumerable.Empty<Node>(), Accessors = Enumerable.Empty<Node>()
    };

    private static SwiftABIParser CreateMinimalParser(TypeDatabase? database = null)
    {
        var abiJson = JsonConvert.SerializeObject(new
        {
            ABIRoot = new { Kind = "Root", Name = "Root", PrintedName = "Root", Children = Array.Empty<object>() }
        });
        var filePath = Path.GetTempFileName();
        try
        {
            File.WriteAllText(filePath, abiJson);
            var ctor = typeof(BindingsGeneration.Demangling.DemanglingResults).GetConstructor(
                BindingFlags.NonPublic | BindingFlags.Instance, binder: null,
                new[] { typeof(BindingsGeneration.Demangling.IReduction[]), typeof(HashSet<string>) }, modifiers: null)!;
            var demangling = (BindingsGeneration.Demangling.DemanglingResults)ctor.Invoke(
                new object[] { Array.Empty<BindingsGeneration.Demangling.IReduction>(), new HashSet<string>() });
            return new SwiftABIParser(filePath, database ?? new TypeDatabase(), demangling, NullLogger.Instance, SwiftInterfaceFacts.Empty);
        }
        finally
        {
            File.Delete(filePath);
        }
    }
}
