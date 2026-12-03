// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Concrete specialization for flat, one-level and two-level nested conformers to
/// <see cref="SwiftBindingsTestLib.NestedKeyMaterial"/>. The former depth check rejected
/// `KeyVault.Agreement.PublicKey` and left only the generic stub. These tests use the concrete
/// overloads for a generic method, specialized initializer factories, and a generic parent.
/// </summary>
public class NestedConformerSpecializationTests : TestBase
{
    public NestedConformerSpecializationTests(TestResults results) : base(results) { }

    // --- Nested-type construction + property read, independent of any CSM path. Proves the
    // nested conformer types themselves marshal correctly before we trust the specialized
    // overloads that consume them.

    public void TestConformers_Construct_AndReadMaterial()
    {
        using var flat = new FlatKeyMaterial(tag: "f");
        AssertEqual("flat:f", flat.Material, "FlatKeyMaterial.Material round-trip");

        using var nested = new SwiftBindingsTestLib.KeyVault.VaultKey(tag: "v");
        AssertEqual("vault:v", nested.Material, "KeyVault.VaultKey.Material round-trip");

        using var deeplyNested = new SwiftBindingsTestLib.KeyVault.Agreement.PublicKey(tag: "p");
        AssertEqual("agree-pub:p", deeplyNested.Material, "KeyVault.Agreement.PublicKey.Material round-trip");
    }

    // --- Shape 1: generic method on a non-generic host. The specializer emits one concrete
    // RegisterKey overload per conformer. The concrete String return isolates the
    // nested-conformer dimension from any generic-return concern.

    public void TestRegisterKey_FlatAndNestedConformers()
    {
        using var registrar = new KeyRegistrar(realm: "realm");
        using var flat = new FlatKeyMaterial(tag: "f");
        using var nested = new SwiftBindingsTestLib.KeyVault.VaultKey(tag: "v");
        using var deeplyNested = new SwiftBindingsTestLib.KeyVault.Agreement.PublicKey(tag: "p");

        AssertEqual("realm/flat:f", registrar.RegisterKey(flat), "RegisterKey(FlatKeyMaterial) overload");
        AssertEqual("realm/vault:v", registrar.RegisterKey(nested), "RegisterKey(KeyVault.VaultKey) overload");
        // The two-level specialization is the regression witness.
        AssertEqual("realm/agree-pub:p", registrar.RegisterKey(deeplyNested),
            "RegisterKey(KeyVault.Agreement.PublicKey) overload");
    }

    // --- Shape 2: generic initializer. The specializer emits one From{Conformer} static
    // factory per conformer.

    public void TestSealedKey_FromFlatAndNestedConformers()
    {
        {
            using var key = new FlatKeyMaterial(tag: "f");
            using var sealed_ = SealedKey.FromSwiftBindingsTestLibFlatKeyMaterial(key);
            AssertEqual("sealed[flat:f]", sealed_.Descriptor,
                "SealedKey.From(FlatKeyMaterial) factory");
        }

        {
            using var key = new SwiftBindingsTestLib.KeyVault.VaultKey(tag: "v");
            using var sealed_ = SealedKey.FromSwiftBindingsTestLibKeyVaultVaultKey(key);
            AssertEqual("sealed[vault:v]", sealed_.Descriptor,
                "SealedKey.From(KeyVault.VaultKey) factory");
        }

        {
            using var key = new SwiftBindingsTestLib.KeyVault.Agreement.PublicKey(tag: "p");
            using var sealed_ = SealedKey.FromSwiftBindingsTestLibKeyVaultAgreementPublicKey(key);
            AssertEqual("sealed[agree-pub:p]", sealed_.Descriptor,
                "SealedKey.From(KeyVault.Agreement.PublicKey) factory");
        }
    }

    // --- Shape 3: generic parent type. Each closed receiver (KeyVaultBox<Conformer>) gets a
    // From{Conformer} factory plus a Describe extension method, emitted per conformer into a
    // dedicated {Parent}{Conformer}CsmExtensions static class.

    public void TestKeyVaultBox_FlatAndNestedConformers_Describe()
    {
        {
            using var seed = new FlatKeyMaterial(tag: "f");
            using var box = KeyVaultBoxSwiftBindingsTestLib_FlatKeyMaterialCsmExtensions
                .FromSwiftBindingsTestLibFlatKeyMaterial(seed);
            AssertEqual("box[flat:f]", box.GetDescribe(),
                "KeyVaultBox<FlatKeyMaterial>.Describe extension");
        }

        {
            using var seed = new SwiftBindingsTestLib.KeyVault.VaultKey(tag: "v");
            using var box = KeyVaultBoxSwiftBindingsTestLib_KeyVault_VaultKeyCsmExtensions
                .FromSwiftBindingsTestLibKeyVaultVaultKey(seed);
            AssertEqual("box[vault:v]", box.GetDescribe(),
                "KeyVaultBox<KeyVault.VaultKey>.Describe extension");
        }

        {
            using var seed = new SwiftBindingsTestLib.KeyVault.Agreement.PublicKey(tag: "p");
            using var box = KeyVaultBoxSwiftBindingsTestLib_KeyVault_Agreement_PublicKeyCsmExtensions
                .FromSwiftBindingsTestLibKeyVaultAgreementPublicKey(seed);
            AssertEqual("box[agree-pub:p]", box.GetDescribe(),
                "KeyVaultBox<KeyVault.Agreement.PublicKey>.Describe extension");
        }
    }

    // --- Seed round-trip through the generic parent: reads the stored conformer back out and
    // re-reads its material, witnessing that the parent's T payload survives the closed-generic
    // factory + Seed getter for a two-level-nested T.
    public void TestKeyVaultBox_TwoLevelNestedConformer_SeedRoundTrip()
    {
        using var seed = new SwiftBindingsTestLib.KeyVault.Agreement.PublicKey(tag: "rt");
        using var box = KeyVaultBoxSwiftBindingsTestLib_KeyVault_Agreement_PublicKeyCsmExtensions
            .FromSwiftBindingsTestLibKeyVaultAgreementPublicKey(seed);
        using var recovered = box.Seed;
        AssertEqual("agree-pub:rt", recovered.Material,
            "KeyVaultBox<KeyVault.Agreement.PublicKey>.Seed payload round-trip");
    }

    // --- Collision-renamed conformer: CollisionVault.Entry is the property/type-name clash that
    // renames the nested *type* to EntryInfo while the property keeps its name. The conformer's
    // C# name is cached at conformance-index time (pre-rename, "Entry"), so every CSM type
    // reference must re-resolve the live name (EntryInfo) at emission. The synthetic factory and
    // extension-class names still derive from the cached Swift name (..._CollisionVault_Entry),
    // so these tests pin BOTH halves of the split: name-by-cache, type-by-live-lookup. Without
    // the re-resolution they would name the non-existent CollisionVault.Entry and fail to compile.

    public void TestCollisionConformer_Construct_AndReadMaterial()
    {
        using var key = new SwiftBindingsTestLib.CollisionVault.EntryInfo(tag: "c");
        AssertEqual("collision-entry:c", key.Material,
            "CollisionVault.EntryInfo.material round-trip");
    }

    public void TestRegisterKey_CollisionConformer()
    {
        using var registrar = new KeyRegistrar(realm: "realm");
        using var key = new SwiftBindingsTestLib.CollisionVault.EntryInfo(tag: "c");
        AssertEqual("realm/collision-entry:c", registrar.RegisterKey(key),
            "RegisterKey(CollisionVault.EntryInfo) overload");
    }

    public void TestSealedKey_FromCollisionConformer()
    {
        using var key = new SwiftBindingsTestLib.CollisionVault.EntryInfo(tag: "c");
        using var sealed_ = SealedKey.FromSwiftBindingsTestLibCollisionVaultEntry(key);
        AssertEqual("sealed[collision-entry:c]", sealed_.Descriptor,
            "SealedKey.From(CollisionVault.EntryInfo) factory");
    }

    public void TestKeyVaultBox_CollisionConformer_Describe()
    {
        using var seed = new SwiftBindingsTestLib.CollisionVault.EntryInfo(tag: "c");
        using var box = KeyVaultBoxSwiftBindingsTestLib_CollisionVault_EntryCsmExtensions
            .FromSwiftBindingsTestLibCollisionVaultEntry(seed);
        AssertEqual("box[collision-entry:c]", box.GetDescribe(),
            "KeyVaultBox<CollisionVault.EntryInfo>.Describe extension");
    }

    // --- Collision-renamed PARENT: DerivedVault.Token is renamed to TokenInfo, and that renamed
    // type hosts its OWN generic initializer, so the From{Conformer} factories are emitted inside
    // it and return the enclosing type. Naming that return type from the raw Swift declaration
    // name emits `static Token From…()` inside `class TokenInfo`, which resolves to a different
    // type or to nothing at all. The conformer fixtures above never reach this: there the renamed
    // name is a PARAMETER type, resolved through a different path than the factory return type.

    public void TestDerivedVaultToken_FactoryReturnsRenamedParentType()
    {
        using var flat = new SwiftBindingsTestLib.FlatKeyMaterial(tag: "d1");

        // The explicit return type proves the factory uses the renamed parent type.
        using SwiftBindingsTestLib.DerivedVault.TokenInfo flatToken =
            SwiftBindingsTestLib.DerivedVault.TokenInfo.FromSwiftBindingsTestLibFlatKeyMaterial(flat);
        AssertEqual("derived-token[flat:d1]", flatToken.Descriptor,
            "DerivedVault.TokenInfo.From(FlatKeyMaterial) factory round-trip");

        using var deeplyNested = new SwiftBindingsTestLib.KeyVault.Agreement.PublicKey(tag: "d3");
        using var nestedToken =
            SwiftBindingsTestLib.DerivedVault.TokenInfo.FromSwiftBindingsTestLibKeyVaultAgreementPublicKey(deeplyNested);
        AssertEqual("derived-token[agree-pub:d3]", nestedToken.Descriptor,
            "DerivedVault.TokenInfo.From(KeyVault.Agreement.PublicKey) factory round-trip");
    }

    public void TestDerivedVaultToken_FactoryResultFeedsRenamedProperty()
    {
        using var key = new SwiftBindingsTestLib.CollisionVault.EntryInfo(tag: "d2");
        using var token =
            SwiftBindingsTestLib.DerivedVault.TokenInfo.FromSwiftBindingsTestLibCollisionVaultEntry(key);

        // The vault's `token` property is typed with the renamed nested type, so a factory whose
        // static type were the pre-rename name could not be handed to it.
        using var vault = SwiftBindingsTestLib.DerivedVault.Holding(token);
        AssertEqual("derived-token[collision-entry:d2]", vault.Token.Descriptor,
            "factory result round-trips through the renamed-nested-type property");
    }

    // Throwing struct initializer. The specialized factory writes an opaque struct through an
    // indirect result buffer. The false arm writes the Swift error without initializing that buffer.
    // The public byte[] crosses as two words of Foundation.Data beside the generic key. The
    // descriptor includes the exact info bytes, proving the factory forwarded both arguments.
    public void TestThrowingSealedBox_FromFlatAndNestedConformers_Success()
    {
        {
            using var key = new FlatKeyMaterial(tag: "f");
            using var box = ThrowingSealedBox.FromSwiftBindingsTestLibFlatKeyMaterial(key, new byte[] { 0xAB, 0xCD }, shouldSucceed: true);
            AssertEqual("throwing-sealed[flat:f|info:abcd]", box.Descriptor,
                "ThrowingSealedBox.From(FlatKeyMaterial) throwing factory — success round-trip carries concrete Data info");
        }

        {
            using var key = new SwiftBindingsTestLib.KeyVault.Agreement.PublicKey(tag: "p");
            using var box = ThrowingSealedBox.FromSwiftBindingsTestLibKeyVaultAgreementPublicKey(key, new byte[] { 0x01, 0x02, 0x03 }, shouldSucceed: true);
            AssertEqual("throwing-sealed[agree-pub:p|info:010203]", box.Descriptor,
                "ThrowingSealedBox.From(KeyVault.Agreement.PublicKey) throwing factory — success round-trip carries concrete Data info");
        }
    }

    public void TestThrowingSealedBox_FromCollisionConformer_Success()
    {
        using var key = new SwiftBindingsTestLib.CollisionVault.EntryInfo(tag: "c");
        using var box = ThrowingSealedBox.FromSwiftBindingsTestLibCollisionVaultEntry(key, new byte[] { 0xFF }, shouldSucceed: true);
        AssertEqual("throwing-sealed[collision-entry:c|info:ff]", box.Descriptor,
            "ThrowingSealedBox.From(CollisionVault.EntryInfo) throwing factory — success round-trip carries concrete Data info");
    }

    public void TestThrowingSealedBox_FromFlatAndNestedConformers_Throws()
    {
        {
            using var key = new FlatKeyMaterial(tag: "f");
            AssertThrows<SwiftException>(
                () => ThrowingSealedBox.FromSwiftBindingsTestLibFlatKeyMaterial(key, new byte[] { 0xAB, 0xCD }, shouldSucceed: false),
                "ThrowingSealedBox.From(FlatKeyMaterial) error path surfaces the Swift error as SwiftException");
        }

        {
            using var key = new SwiftBindingsTestLib.KeyVault.Agreement.PublicKey(tag: "p");
            AssertThrows<SwiftException>(
                () => ThrowingSealedBox.FromSwiftBindingsTestLibKeyVaultAgreementPublicKey(key, new byte[] { 0x01, 0x02, 0x03 }, shouldSucceed: false),
                "ThrowingSealedBox.From(KeyVault.Agreement.PublicKey) error path surfaces the Swift error as SwiftException");
        }
    }

    // Throwing class initializer. Swift returns a retained pointer on success and a sentinel
    // on error. C# must observe the error before adopting the pointer.
    public void TestThrowingSealedRef_FromFlatAndNestedConformers_Success()
    {
        {
            using var key = new FlatKeyMaterial(tag: "f");
            using var box = ThrowingSealedRef.FromSwiftBindingsTestLibFlatKeyMaterial(key, new byte[] { 0xDE, 0xAD }, shouldSucceed: true);
            AssertEqual("throwing-ref[flat:f|info:dead]", box.Descriptor,
                "ThrowingSealedRef.From(FlatKeyMaterial) throwing class factory — success round-trip carries concrete Data info");
        }

        {
            using var key = new SwiftBindingsTestLib.KeyVault.Agreement.PublicKey(tag: "p");
            using var box = ThrowingSealedRef.FromSwiftBindingsTestLibKeyVaultAgreementPublicKey(key, new byte[] { 0xBE, 0xEF }, shouldSucceed: true);
            AssertEqual("throwing-ref[agree-pub:p|info:beef]", box.Descriptor,
                "ThrowingSealedRef.From(KeyVault.Agreement.PublicKey) throwing class factory — success round-trip carries concrete Data info");
        }
    }

    public void TestThrowingSealedRef_FromFlatAndNestedConformers_Throws()
    {
        {
            using var key = new FlatKeyMaterial(tag: "f");
            AssertThrows<SwiftException>(
                () => ThrowingSealedRef.FromSwiftBindingsTestLibFlatKeyMaterial(key, new byte[] { 0xDE, 0xAD }, shouldSucceed: false),
                "ThrowingSealedRef.From(FlatKeyMaterial) error path surfaces the Swift error as SwiftException (sentinel not consumed)");
        }

        {
            using var key = new SwiftBindingsTestLib.KeyVault.Agreement.PublicKey(tag: "p");
            AssertThrows<SwiftException>(
                () => ThrowingSealedRef.FromSwiftBindingsTestLibKeyVaultAgreementPublicKey(key, new byte[] { 0xBE, 0xEF }, shouldSucceed: false),
                "ThrowingSealedRef.From(KeyVault.Agreement.PublicKey) error path surfaces the Swift error as SwiftException (sentinel not consumed)");
        }
    }
}
