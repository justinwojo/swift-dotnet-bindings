// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Parity between the new <see cref="TypeResolver"/> and the legacy
/// <see cref="TypeDatabaseExtensions"/> entry points for the three
/// resolver strategies (dynamic self, generic parameter, primitive alias).
/// Each test routes the same <see cref="TypeSpec"/> through both paths and
/// asserts the records (and supporting flags) match.
/// </summary>
public class ResolverParityTests
{
    private static TypeDatabase MakeDbWithSwiftDouble()
    {
        var db = new TypeDatabase();
        var module = new ModuleTypeDatabase("Swift", "/tmp/Swift.dylib");
        var doubleName = SwiftTypeName.FromModuleQualifiedName("Swift.Double");
        module.RegisterType(doubleName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Double"),
            SwiftTypeName = doubleName,
            MetadataAccessor = "$sSd",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct,
        });
        db.AddModuleDatabase(module);
        return db;
    }

    [Theory]
    [InlineData("Self")]
    [InlineData("τ_0_0")]
    [InlineData("T")]
    [InlineData("Swift.Any")]
    [InlineData("Swift.AnyObject")]
    [InlineData("Foundation.Decimal.Type")]
    [InlineData("SwiftUI.View")]
    [InlineData("Swift.Dictionary")]
    public void IntentionalAnyTypeResolutions_AgreeAcrossEntryPoints(string swiftName)
    {
        var db = MakeDbWithSwiftDouble();
        var spec = new NamedTypeSpec(swiftName);
        var record = AssertEntryPoints(db, spec);
        Assert.Equal(TypeDatabaseExtensions.AnyType, record);
        Assert.False(db.TryGetAnyTypeFallbackInfo(spec, out var fallback));
        Assert.Null(fallback);
    }

    [Theory]
    [InlineData("Foundation.TimeInterval", "Swift.Double", "double")]
    [InlineData("UIKit.UIView", "UIKit.UIView", "UIKit.UIView")]
    [InlineData("Swift.OpaquePointer", "Swift.OpaquePointer", "System.IntPtr")]
    public void ConcreteRecords_AgreeAcrossEntryPoints(string input, string identity, string managed)
    {
        var db = MakeDbWithSwiftDouble();
        var spec = new NamedTypeSpec(input);
        var record = AssertEntryPoints(db, spec);
        Assert.Equal(identity, record.SwiftTypeName.ModuleQualifiedName);
        Assert.Equal(managed, record.CSharpTypeName.FullyQualifiedName);
        Assert.False(db.TryGetAnyTypeFallbackInfo(spec, out var fallback));
        Assert.Null(fallback);
    }

    private static TypeRecord AssertEntryPoints(TypeDatabase db, NamedTypeSpec spec)
    {
        Assert.True(TypeResolver.Default.TryResolve(spec, new ResolutionContext(db), out var direct), spec.ToString());
        var record = Assert.IsType<TypeRecord>(direct!.Record);
        Assert.True(db.TryGetTypeRecord(spec, out var viaTry), spec.ToString());
        Assert.Equal(record, viaTry);
        Assert.Equal(record, db.GetTypeRecordOrAnyType(spec));
        Assert.Equal(record, db.GetTypeRecordOrThrow(spec));
        Assert.True(db.IsTypeProcessed(spec), spec.ToString());
        return record;
    }

    [Fact]
    public void PrimitiveAlias_FallsThroughLegacyWhenUnderlyingPrimitiveMissing()
    {
        // Mirrors the pre-migration behaviour of TryResolvePrimitiveTypeAlias:
        // when Swift.Double is not registered, the alias must NOT resolve
        // through the resolver — callers fall through to the next legacy
        // stage (ObjC bridge / SwiftTypeName lookup) for backwards compat.
        var emptyDb = new TypeDatabase();
        var spec = new NamedTypeSpec("Foundation.TimeInterval");

        var resolved = TypeResolver.Default.TryResolve(spec, new ResolutionContext(emptyDb), out var resolverResult);

        Assert.False(resolved);
        Assert.Null(resolverResult);
    }

    [Fact]
    public void SupplementOwnedIdentity_IsProcessedAndResolvesAcrossEntryPoints()
    {
        // The reference collector is thread-local. A new thread exercises its state before
        // any lookup has recorded a module, even when the test host reuses worker threads.
        Exception? failure = null;
        var thread = new Thread(() => failure = Record.Exception(() =>
        {
            Assert.Empty(CrossModuleBindingReferences.Current);

            var db = MakeDbWithSwiftDouble();
            var record = AssertEntryPoints(db, new NamedTypeSpec("Foundation.Locale.Language"));
            Assert.Equal("Foundation.Locale.Language", record.SwiftTypeName.ModuleQualifiedName);
            Assert.Equal("Foundation", Assert.Single(CrossModuleBindingReferences.Current));

            CrossModuleBindingReferences.Reset();
            Assert.Empty(CrossModuleBindingReferences.Current);
        }));
        thread.Start();
        thread.Join();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    [Fact]
    public void EntryPoints_AgreeWithResolverDirect_BoundSimd3()
    {
        // Bound-generic SIMD3<Float> goes through BoundGenericSimdAliasStrategy,
        // which depends on simd.simd_float3 being present in the database. The
        // [InlineData] form can't carry generic parameters, so this case is a
        // standalone Fact; the assertions match EntryPoints_AgreeWithResolverDirect.
        var db = MakeDbWithSwiftDouble();
        var simdModule = new ModuleTypeDatabase("simd", "/tmp/simd.dylib");
        var aliasName = SwiftTypeName.FromModuleQualifiedName("simd.simd_float3");
        simdModule.RegisterType(aliasName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System.Numerics", "Vector3"),
            SwiftTypeName = aliasName,
            MetadataAccessor = string.Empty,
            Flags = TypeRecordFlags.Frozen | TypeRecordFlags.HasFloatFields,
            Kind = TypeRecordKind.Struct,
        });
        db.AddModuleDatabase(simdModule);

        var spec = new NamedTypeSpec("Swift.SIMD3", new TypeSpec[]
        {
            new NamedTypeSpec("Swift.Float"),
        });
        var record = AssertEntryPoints(db, spec);
        Assert.Equal("simd.simd_float3", record.SwiftTypeName.ModuleQualifiedName);
        Assert.Equal("System.Numerics.Vector3", record.CSharpTypeName.FullyQualifiedName);
    }

    [Fact]
    public void Existential_FallbackInfoFlowsThroughResolver()
    {
        // The existential strategy is the only strategy that sets
        // SyntheticFallback. The shim entry point reads it directly, so the
        // existential fallback message must round-trip without any legacy
        // re-classification logic.
        var db = MakeDbWithSwiftDouble();
        var spec = new NamedTypeSpec("any Swift.Encoder");
        Assert.Equal(TypeDatabaseExtensions.AnyType, AssertEntryPoints(db, spec));

        var fallback = db.TryGetAnyTypeFallbackInfo(spec, out var info);

        Assert.True(fallback);
        Assert.NotNull(info);
        Assert.Equal("Existential type fallback", info!.Value.Reason);
    }

    [Fact]
    public void SinglePathPolicy_LegacyEntryPointsBodiesAreResolverCalls()
    {
        // Single-path policy: the four legacy NamedTypeSpec overloads must
        // collapse into resolver calls. A type that the resolver cannot claim
        // must reach the canonical "missing from database" / throw / false
        // failure modes — there must be no leftover inline branch making a
        // separate decision. The "Made.Up.Type" identity below misses every
        // strategy in the chain (no DB record, not ObjC, not Apple-unsupported,
        // not a metatype, …) and exercises the failure surface of each
        // overload. "MissingType" name is deliberate — anything ending in
        // ".Type" would route through MetatypeStrategy.
        var db = MakeDbWithSwiftDouble();
        var spec = new NamedTypeSpec("MadeUp.MissingIdentity");
        var ctx = new ResolutionContext(db);

        Assert.False(TypeResolver.Default.TryResolve(spec, ctx, out _));

        Assert.False(db.IsTypeProcessed(spec));
        Assert.False(db.TryGetTypeRecord(spec, out var maybeRecord));
        Assert.Null(maybeRecord);
        Assert.Equal(TypeDatabaseExtensions.AnyType, db.GetTypeRecordOrAnyType(spec));
        Assert.Throws<Exception>(() => db.GetTypeRecordOrThrow(spec));
        Assert.True(db.TryGetAnyTypeFallbackInfo(spec, out var fallback));
        Assert.NotNull(fallback);
        Assert.Equal("Type is missing from the type database", fallback!.Value.Reason);
    }

    // -------------------------------------------------------------------------
    // F10 Stage 17 — direct-strategy parity for the remaining raw-name cascade
    // arms (4 out-of-module, 5 cross-module alias, 6 Swift.Error). Each new
    // strategy is invoked DIRECTLY — not through Default, where it is shadowed by
    // DatabaseLookupStrategy until the Stage 18 split — and asserted to reproduce
    // its inline arm in TryGetTypeRecordWithoutSupplement, record for record.
    // -------------------------------------------------------------------------

    [Fact]
    public void OutOfModuleLookupStrategy_MirrorsArm4()
    {
        var db = MakeDbWithSwiftDouble();
        // Register an out-of-module type: no loaded module DB for "Ghost", so
        // UpdateTypeRecord falls through to the _outOfModuleTypes cache (arm 4).
        var name = SwiftTypeName.FromModuleQualifiedName("Ghost.Spectre");
        db.UpdateTypeRecord(name, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Ghost", "Spectre"),
            SwiftTypeName = name,
            MetadataAccessor = "$sGhost",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct,
        });

        var spec = new NamedTypeSpec("Ghost.Spectre");
        var strategy = new OutOfModuleLookupStrategy();

        var claimed = strategy.TryResolve(spec, new ResolutionContext(db), out var result);
        var armHit = db.TryGetTypeRecordWithoutSupplement(name, out var armRecord);

        Assert.True(armHit);
        Assert.True(claimed);
        Assert.NotNull(result);
        Assert.Equal(armRecord, result!.Record);
        Assert.Equal("strategy:OutOfModuleLookup", result.Provenance!.Source);
    }

    [Fact]
    public void CrossModuleAliasStrategy_MirrorsArm5()
    {
        var db = MakeDbWithSwiftDouble();
        // Register the canonical base ManagedSettings.Token so the built-in
        // FamilyControls.ApplicationToken alias (→ ManagedSettings.Token<…>)
        // resolves once the strategy strips the generic argument.
        var module = new ModuleTypeDatabase("ManagedSettings", "/tmp/ManagedSettings.dylib");
        var tokenName = SwiftTypeName.FromModuleQualifiedName("ManagedSettings.Token");
        module.RegisterType(tokenName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ManagedSettings", "Token"),
            SwiftTypeName = tokenName,
            MetadataAccessor = "$sTok",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct,
        });
        db.AddModuleDatabase(module);

        var aliasName = SwiftTypeName.FromModuleQualifiedName("FamilyControls.ApplicationToken");
        var spec = new NamedTypeSpec("FamilyControls.ApplicationToken");
        var strategy = new CrossModuleAliasStrategy();

        var claimed = strategy.TryResolve(spec, new ResolutionContext(db), out var result);
        var armHit = db.TryGetTypeRecordWithoutSupplement(aliasName, out var armRecord);

        Assert.True(armHit);
        Assert.True(claimed);
        Assert.NotNull(result);
        Assert.Equal(armRecord, result!.Record);
        Assert.Equal("ManagedSettings.Token", result.Record!.SwiftTypeName.ModuleQualifiedName);
        Assert.Equal("strategy:CrossModuleAlias", result.Provenance!.Source);
    }

    [Fact]
    public void SwiftErrorStrategy_MirrorsArm6()
    {
        var db = MakeDbWithSwiftDouble();
        var name = SwiftTypeName.FromModuleQualifiedName("Swift.Error");
        var spec = new NamedTypeSpec("Swift.Error");
        var strategy = new SwiftErrorStrategy();

        var claimed = strategy.TryResolve(spec, new ResolutionContext(db), out var result);
        var armHit = db.TryGetTypeRecordWithoutSupplement(name, out var armRecord);

        Assert.True(armHit);
        Assert.True(claimed);
        Assert.NotNull(result);
        Assert.Equal(armRecord, result!.Record);
        Assert.Equal(TypeDatabaseExtensions.SwiftErrorType, result.Record);
        Assert.Equal("strategy:SwiftError", result.Provenance!.Source);
    }

    [Fact]
    public void DatabaseCascadeStrategies_AreLiveInDefault_RecordIdentityUnchanged()
    {
        // F10 Stage 18 collapsed DatabaseLookupStrategy down to arms 2+3, making
        // the OutOfModule/CrossModuleAlias/SwiftError strategies the live source
        // of arms 4/5/6 in Default. The resolved RECORD is unchanged from the
        // pre-collapse black box — Swift.Error still maps to SwiftErrorType — but
        // the winning strategy is now SwiftErrorStrategy itself, not the black-box
        // DatabaseLookup. Provenance is diagnostic-only (read by no production
        // code), so this strategy-attribution shift is the intended Stage 18 delta
        // while record identity, the output-affecting fact, holds.
        var db = MakeDbWithSwiftDouble();
        var spec = new NamedTypeSpec("Swift.Error");

        var resolved = TypeResolver.Default.TryResolve(spec, new ResolutionContext(db), out var result);

        Assert.True(resolved);
        Assert.NotNull(result);
        Assert.Equal(TypeDatabaseExtensions.SwiftErrorType, result!.Record);
        Assert.Equal("strategy:SwiftError", result.Provenance!.Source);
    }

    [Fact]
    public void DatabaseCascade_IsSplicedIntoDefault_AsContiguousArmsTwoThroughSix()
    {
        // The raw-name adapter (TryGetTypeRecordWithoutSupplement) and the Default
        // chain must run the SAME cascade instances in the SAME order, so the two
        // resolution surfaces cannot drift. Pin that the four cascade strategies
        // appear contiguously in Default, in arm order, right after AppleSupplement
        // and ahead of the ObjCBridging fallback. Only the registered Apple
        // integer-enum arm may sit between the cascade and that fallback: it needs
        // to lose to every database record yet still claim names the bridge
        // fallback declines.
        var names = TypeResolver.Default.Strategies.Select(s => s.Name).ToArray();
        var cascadeNames = TypeResolver.DatabaseCascade.Select(s => s.Name).ToArray();

        Assert.Equal(
            new[] { "DatabaseLookup", "OutOfModuleLookup", "CrossModuleAlias", "SwiftError" },
            cascadeNames);

        var start = Array.IndexOf(names, "DatabaseLookup");
        Assert.True(start > Array.IndexOf(names, "AppleSupplement"));
        Assert.Equal(cascadeNames, names.Skip(start).Take(cascadeNames.Length).ToArray());
        Assert.Equal(
            new[] { "RegisteredAppleEnum", "ObjCBridging" },
            names.Skip(start + cascadeNames.Length).ToArray());
    }
}
