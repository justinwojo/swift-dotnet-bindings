// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Diagnostics.CodeAnalysis;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Resolver-core contract: dispatch order, skip-reason propagation,
/// argument validation, and the throw-shape of <see cref="TypeResolver.Resolve"/>.
/// </summary>
public class TypeResolverTests
{
    private sealed class FixedStrategy : IResolutionStrategy
    {
        private readonly Func<TypeSpec, ResolutionContext, TypeResolutionResult> _factory;
        private readonly Func<TypeSpec, bool> _claims;
        public int InvocationCount { get; private set; }

        public FixedStrategy(string name, Func<TypeSpec, bool> claims, Func<TypeSpec, ResolutionContext, TypeResolutionResult> factory)
        {
            Name = name;
            _claims = claims;
            _factory = factory;
        }

        public string Name { get; }

        public bool TryResolve(TypeSpec typeSpec, ResolutionContext context, [NotNullWhen(true)] out TypeResolutionResult? result)
        {
            InvocationCount++;
            if (_claims(typeSpec))
            {
                result = _factory(typeSpec, context);
                return true;
            }
            result = null;
            return false;
        }
    }

    private static TypeRecord MakeRecord(string fqName) => new()
    {
        CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Tests", fqName),
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"Tests.{fqName}"),
        MetadataAccessor = string.Empty,
        Flags = TypeRecordFlags.Frozen,
        Kind = TypeRecordKind.Struct,
    };

    [Fact]
    public void TryResolve_FirstMatchingStrategyWins()
    {
        var first = MakeRecord("First");
        var second = MakeRecord("Second");

        var firstStrategy = new FixedStrategy(
            "First",
            _ => true,
            (_, _) => new TypeResolutionResult(first));
        var secondStrategy = new FixedStrategy(
            "Second",
            _ => true,
            (_, _) => new TypeResolutionResult(second));

        var resolver = new TypeResolver(new IResolutionStrategy[] { firstStrategy, secondStrategy });
        var resolved = resolver.TryResolve(new NamedTypeSpec("X"), new ResolutionContext(new TypeDatabase()), out var result);

        Assert.True(resolved);
        Assert.NotNull(result);
        Assert.Same(first, result!.Record);
        Assert.Equal(1, firstStrategy.InvocationCount);
        Assert.Equal(0, secondStrategy.InvocationCount);
    }

    [Fact]
    public void TryResolve_FallsThroughWhenStrategyDeclines()
    {
        var match = MakeRecord("Match");

        var skipping = new FixedStrategy("Skip", _ => false, (_, _) => throw new InvalidOperationException());
        var matching = new FixedStrategy("Match", _ => true, (_, _) => new TypeResolutionResult(match));

        var resolver = new TypeResolver(new IResolutionStrategy[] { skipping, matching });
        var resolved = resolver.TryResolve(new NamedTypeSpec("X"), new ResolutionContext(new TypeDatabase()), out var result);

        Assert.True(resolved);
        Assert.Same(match, result!.Record);
        Assert.Equal(1, skipping.InvocationCount);
        Assert.Equal(1, matching.InvocationCount);
    }

    [Fact]
    public void NoMatchingStrategy_DistinguishesTryResolveFromResolve()
    {
        var resolver = new TypeResolver(Array.Empty<IResolutionStrategy>());

        var resolved = resolver.TryResolve(new NamedTypeSpec("X"), new ResolutionContext(new TypeDatabase()), out var result);

        Assert.False(resolved);
        Assert.Null(result);
        Assert.Throws<InvalidOperationException>(() =>
            resolver.Resolve(new NamedTypeSpec("X"), new ResolutionContext(new TypeDatabase())));
    }

    [Fact]
    public void ClaimWithoutARecord_PreservesItsReasonAndFailsResolve()
    {
        var skipping = new FixedStrategy(
            "Skipping",
            _ => true,
            (_, _) => new TypeResolutionResult(
                Record: null,
                SkipReason: "intentional-skip",
                Provenance: new ResolutionProvenance("strategy:Skipping")));

        var resolver = new TypeResolver(new[] { skipping });
        var resolved = resolver.TryResolve(new NamedTypeSpec("X"), new ResolutionContext(new TypeDatabase()), out var result);

        Assert.True(resolved);
        Assert.NotNull(result);
        Assert.Null(result!.Record);
        Assert.False(result.IsResolved);
        Assert.Equal("intentional-skip", result.SkipReason);
        Assert.Equal("strategy:Skipping", result.Provenance!.Source);
        Assert.Throws<InvalidOperationException>(() =>
            resolver.Resolve(new NamedTypeSpec("X"), new ResolutionContext(new TypeDatabase())));
    }

    [Fact]
    public void Constructor_NullStrategies_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new TypeResolver(null!));
    }

    [Fact]
    public void TryResolve_NullArgs_Throws()
    {
        var resolver = new TypeResolver(Array.Empty<IResolutionStrategy>());

        Assert.Throws<ArgumentNullException>(() =>
            resolver.TryResolve(null!, new ResolutionContext(new TypeDatabase()), out _));
        Assert.Throws<ArgumentNullException>(() =>
            resolver.TryResolve(new NamedTypeSpec("X"), null!, out _));
    }

    [Fact]
    public void Default_RegistersFullStrategyChainInDispatchOrder()
    {
        // The dispatch order is correctness-sensitive — Metatype must precede
        // Existential (otherwise nested-form metatypes get classified as
        // existential fallback), AppleSupplement must precede DatabaseLookup
        // (so Apple supplement projections take priority over any incidental
        // module DB entry of the same name), and BareGenericGuard must precede
        // BoundGenericSimdAlias (the bare guard fires only when no generic args
        // are present, so the ordering matters only in tandem with SIMD's
        // bound-generic claim contract). The three raw-name cascade arms
        // (OutOfModuleLookup arm 4, CrossModuleAlias arm 5, SwiftError arm 6)
        // sit immediately after DatabaseLookup in the SAME order they run inside
        // TryGetTypeRecordWithoutSupplement — F10 Stage 17 registers them
        // shadowed (DatabaseLookup still black-boxes arms 2–6) and Stage 18
        // splits DatabaseLookup down to arms 2+3 to make them live. The registered
        // Apple integer-enum arm sits after the whole cascade (a hand-authored
        // database record still wins) and before the ObjC bridge fallback (which
        // declines names the framework registry lists as value types, so a
        // registry-described enum would otherwise reach the end unresolved). Pin
        // the full sequence so a regression surfaces here and not as a parity test
        // failure two screens away.
        var names = TypeResolver.Default.Strategies.Select(s => s.Name).ToArray();

        (string Earlier, string Later, string Reason)[] criticalPairs =
        [
            ("Metatype", "Existential", "Nested metatypes must resolve before they can be classified as existential fallbacks."),
            ("AppleSupplement", "DatabaseLookup", "Supplement projections win over incidental module database records."),
            ("BareGenericGuard", "BoundGenericSimdAlias", "The bare generic guard short-circuits before the SIMD bound-generic claim."),
            ("SwiftAnyAnyObject", "Pointer", "Swift.Any and Swift.AnyObject must be claimed before pointer fallback."),
            ("DatabaseLookup", "RegisteredAppleEnum", "A hand-authored database record wins over the registry description."),
            ("RegisteredAppleEnum", "ObjCBridging", "The registry resolves its enums before the ObjC bridge fallback declines them."),
        ];
        Assert.All(criticalPairs, pair =>
        {
            var earlierIndex = Array.IndexOf(names, pair.Earlier);
            var laterIndex = Array.IndexOf(names, pair.Later);
            Assert.True(earlierIndex >= 0 && earlierIndex < laterIndex,
                $"Expected '{pair.Earlier}' (index {earlierIndex}) before '{pair.Later}' (index {laterIndex}). {pair.Reason}");
        });

        Assert.Equal(new[]
        {
            "DynamicSelf",
            "GenericParameter",
            "PrimitiveAlias",
            "Metatype",
            "Existential",
            "ProtocolComposition",
            "SwiftAnyAnyObject",
            "Pointer",
            "UnsupportedAppleModule",
            "BareGenericGuard",
            "BoundGenericSimdAlias",
            "AppleSupplement",
            "DatabaseLookup",
            "OutOfModuleLookup",
            "CrossModuleAlias",
            "SwiftError",
            "RegisteredAppleEnum",
            "ObjCBridging",
        }, names);
    }

    [Fact]
    public void DynamicSelfStrategy_ResolvesSelfToAnyType()
    {
        var strategy = new DynamicSelfStrategy();

        var resolved = strategy.TryResolve(
            new NamedTypeSpec("Self"),
            new ResolutionContext(new TypeDatabase()),
            out var result);

        Assert.True(resolved);
        Assert.Equal(TypeDatabaseExtensions.AnyType, result!.Record);
        Assert.Equal("strategy:DynamicSelf", result.Provenance!.Source);
    }

    [Fact]
    public void DynamicSelfStrategy_DoesNotMatchUnrelatedType()
    {
        var strategy = new DynamicSelfStrategy();

        var resolved = strategy.TryResolve(
            new NamedTypeSpec("Foundation.NSObject"),
            new ResolutionContext(new TypeDatabase()),
            out var result);

        Assert.False(resolved);
        Assert.Null(result);
    }

    [Theory]
    [InlineData("τ_0_0")]
    [InlineData("τ_1_0")]
    [InlineData("T")]
    [InlineData("U")]
    [InlineData("T0")]
    public void GenericParameterStrategy_ResolvesGenericNamesToAnyType(string name)
    {
        var strategy = new GenericParameterStrategy();

        var resolved = strategy.TryResolve(
            new NamedTypeSpec(name),
            new ResolutionContext(new TypeDatabase()),
            out var result);

        Assert.True(resolved);
        Assert.Equal(TypeDatabaseExtensions.AnyType, result!.Record);
        Assert.Equal("strategy:GenericParameter", result.Provenance!.Source);
    }

    [Theory]
    [InlineData("Element")] // Long conventional name — not classified as a generic param by the helper.
    [InlineData("Foundation.Locale")]
    [InlineData("Self.Hello")]
    public void GenericParameterStrategy_DoesNotMatchLongerNames(string name)
    {
        var strategy = new GenericParameterStrategy();

        var resolved = strategy.TryResolve(
            new NamedTypeSpec(name),
            new ResolutionContext(new TypeDatabase()),
            out var result);

        Assert.False(resolved);
        Assert.Null(result);
    }

    [Theory]
    [InlineData("Foundation.TimeInterval", "Swift.Double", "Double", "$sSd")]
    [InlineData("Darwin.OSStatus", "Swift.Int32", "Int32", "$ss5Int32V")]
    [InlineData("AVFAudio.AVAudioFrameCount", "Swift.UInt32", "UInt32", "$ss6UInt32V")]
    public void PrimitiveAliasStrategy_ResolvesTheCorrectSignedWidth(string alias, string swiftName, string managed, string accessor)
    {
        // OSStatus and AVAudioFrameCount appear in audio callback signatures.
        var db = LoadDatabaseWithPrimitive(swiftName, managed, accessor);
        var strategy = new PrimitiveAliasStrategy();

        Assert.True(strategy.TryResolve(new NamedTypeSpec(alias), new ResolutionContext(db), out var result));
        Assert.Equal(swiftName, result!.Record!.SwiftTypeName.ModuleQualifiedName);
        Assert.Equal("strategy:PrimitiveAlias", result.Provenance!.Source);
    }

    [Fact]
    public void PrimitiveAliasStrategy_FallsThroughWhenUnderlyingMissing()
    {
        // Without Swift.Double loaded the strategy must DECLINE — semantics
        // identical to the legacy TryResolvePrimitiveTypeAlias helper.
        var strategy = new PrimitiveAliasStrategy();

        var resolved = strategy.TryResolve(
            new NamedTypeSpec("Foundation.TimeInterval"),
            new ResolutionContext(new TypeDatabase()),
            out var result);

        Assert.False(resolved);
        Assert.Null(result);
    }

    [Fact]
    public void PrimitiveAliasStrategy_DoesNotMatchUnknownAlias()
    {
        var strategy = new PrimitiveAliasStrategy();

        var resolved = strategy.TryResolve(
            new NamedTypeSpec("Foundation.NotARealAlias"),
            new ResolutionContext(LoadDatabaseWithSwiftDouble()),
            out var result);

        Assert.False(resolved);
        Assert.Null(result);
    }

    private static TypeDatabase LoadDatabaseWithSwiftDouble()
        => LoadDatabaseWithPrimitive("Swift.Double", "Double", "$sSd");

    private static TypeDatabase LoadDatabaseWithPrimitive(string swiftQualified, string netName, string metadataAccessor)
    {
        var db = new TypeDatabase();
        var module = new ModuleTypeDatabase("Swift", "/tmp/Swift.dylib");
        var name = SwiftTypeName.FromModuleQualifiedName(swiftQualified);
        module.RegisterType(name, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", netName),
            SwiftTypeName = name,
            MetadataAccessor = metadataAccessor,
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct,
        });
        db.AddModuleDatabase(module);
        return db;
    }
}
