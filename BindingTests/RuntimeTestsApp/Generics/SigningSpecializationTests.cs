// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

// EdCurve is a caseless Swift enum used as a namespace with a nested `Signing` enum, so the
// generator emits it as a nested `namespace EdCurve` under SwiftBindingsTestLib. The key type
// is therefore SwiftBindingsTestLib.EdCurve.Signing.PrivateKey, aliased here.
using PrivateKey = global::SwiftBindingsTestLib.EdCurve.Signing.PrivateKey;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Concrete specialization of method-level <c>MessageBytes</c> generics on a nested signing key.
/// The <c>Foundation.Data</c> return projects to <c>byte[]</c> and uses the indirect-result
/// path. The old specialization gate left a generic-only stub because the public return
/// type does not implement <c>ISwiftObject</c>. The <c>SignBlob</c> and <c>Verify</c>
/// controls cover the already supported struct and Bool returns.
/// </summary>
public class SigningSpecializationTests : TestBase
{
    public SigningSpecializationTests(TestResults results) : base(results) { }

    private static byte[] ExpectedSignature(string seed, string messageText) =>
        System.Text.Encoding.UTF8.GetBytes(messageText + "ed[" + seed + "]");

    private static byte[] ExpectedContextSignature(string seed, string messageText, string contextText) =>
        System.Text.Encoding.UTF8.GetBytes(messageText + "|" + contextText + "ed[" + seed + "]");

    private void AssertBytesEqual(byte[] expected, byte[] actual, string label)
    {
        if (actual is null)
            throw new AssertionException($"{label}: expected {expected.Length} bytes, got null");
        if (actual.Length != expected.Length)
            throw new AssertionException(
                $"{label}: expected {expected.Length} bytes, got {actual.Length}");
        for (int i = 0; i < expected.Length; i++)
            if (actual[i] != expected[i])
                throw new AssertionException(
                    $"{label}: byte[{i}] expected 0x{expected[i]:X2}, got 0x{actual[i]:X2}");
    }

    // --- Foundation.Data return (the fixed case): byte[]-projecting indirect result ---

    public void TestPrivateKey_Sign_PlainMessageAndContextTag_RoundTripBytes()
    {
        using var key = new PrivateKey("k1");

        // Each specialization marshals owned Foundation.Data through an indirect result.
        using var message = new PlainMessage("hi");
        byte[] signature = key.Sign(message);
        AssertBytesEqual(ExpectedSignature("k1", "hi"), signature,
            "Sign(PlainMessage) — Foundation.Data return must round-trip the signature bytes");

        using var context = new ContextTag("ctx");
        byte[] contextSignature = key.Sign(context);
        AssertBytesEqual(ExpectedSignature("k1", "ctx"), contextSignature,
            "Sign(ContextTag) — second conformer's Foundation.Data return must round-trip");
    }

    public void TestPrivateKey_Sign_DistinctSeeds_ProduceDistinctSignatures()
    {
        // Payload observability: the signature suffix is derived from `self.seed`, so two
        // keys must sign the same message differently. Distinguishes "return marshalling
        // works" from "the @_cdecl never reads self" — a self-pointer regression would make
        // both signatures identical (or empty).
        using var keyA = new PrivateKey("alpha");
        using var keyB = new PrivateKey("beta");
        using var message = new PlainMessage("msg");
        byte[] sigA = keyA.Sign(message);
        byte[] sigB = keyB.Sign(message);
        AssertBytesEqual(ExpectedSignature("alpha", "msg"), sigA,
            "Sign with seed 'alpha' — self.seed must reach the @_cdecl body");
        AssertBytesEqual(ExpectedSignature("beta", "msg"), sigB,
            "Sign with seed 'beta' — self.seed must reach the @_cdecl body");
    }

    // --- Context-string: TWO method-level generics, Foundation.Data return (Signature<D,C>) ---

    public void TestPrivateKey_SignWithContext_MixedConformerPairs_RoundTripBytes()
    {
        {
            using var key = new PrivateKey("k1");
            using var message = new PlainMessage("hi");
            using var context = new ContextTag("ctx");
            byte[] signature = key.SignWithContext(message, context);
            AssertBytesEqual(ExpectedContextSignature("k1", "hi", "ctx"), signature,
                "SignWithContext(PlainMessage, ContextTag) — 2-generic Data return must round-trip");
        }

        {
            // Swap the conformer in each generic slot to exercise a different overload.
            using var key = new PrivateKey("k9");
            using var message = new ContextTag("aa");
            using var context = new PlainMessage("bbb");
            byte[] signature = key.SignWithContext(message, context);
            AssertBytesEqual(ExpectedContextSignature("k9", "aa", "bbb"), signature,
                "SignWithContext(ContextTag, PlainMessage) — opposite cartesian cell must round-trip");
        }
    }

    // --- Context-string verify: THREE method-level generics, Bool return (IsValidSignature<S,D,C>) ---

    public void TestPrivateKey_VerifyWithContext_LongAndShortSignatureOverloads()
    {
        using var key = new PrivateKey("k4");

        {
            // 3-way cartesian, Bool return: sig.count >= message.count + context.count.
            using var signature = new PlainMessage("abcdef"); // 6
            using var message = new PlainMessage("ab");        // 2
            using var context = new ContextTag("cd");          // 2  -> 6 >= 4 true
            AssertTrue(key.VerifyWithContext(signature, message, context),
                "VerifyWithContext(PlainMessage, PlainMessage, ContextTag) accepts 6 bytes for 2+2");
        }

        {
            using var signature = new ContextTag("ab");        // 2
            using var message = new PlainMessage("abc");       // 3
            using var context = new PlainMessage("de");        // 2  -> 2 >= 5 false
            AssertFalse(key.VerifyWithContext(signature, message, context),
                "VerifyWithContext(ContextTag, PlainMessage, PlainMessage) rejects 2 bytes for 3+2");
        }
    }

    // --- ISwiftObject struct return (control that already worked) ---

    public void TestPrivateKey_SignBlob_PlainMessage_RoundTripsDescriptor()
    {
        // SignatureBlob is an ISwiftObject — its indirect-result return was already admitted
        // by the TypeRecord flag check (non-frozen/memory-managed arm). Keeps the
        // already-passing ISwiftObject return shape in the regression set so the gate
        // relaxation doesn't perturb it.
        using var key = new PrivateKey("k2");
        using var message = new PlainMessage("hi");
        using var blob = key.SignBlob(message);
        AssertEqual("ed[k2]:2", blob.Descriptor,
            "SignBlob(PlainMessage) — ISwiftObject struct return descriptor must round-trip");
    }

    // --- Bool return, two method-level generics (control that already worked) ---

    public void TestPrivateKey_Verify_LongAndShortSignatureOverloads()
    {
        using var key = new PrivateKey("k3");

        {
            using var signature = new PlainMessage("hello");
            using var message = new PlainMessage("hi");
            AssertTrue(key.Verify(signature, message),
                "Verify(PlainMessage, PlainMessage) accepts a five-byte signature for a two-byte message");
        }

        {
            using var signature = new ContextTag("hi");
            using var message = new PlainMessage("hello");
            AssertFalse(key.Verify(signature, message),
                "Verify(ContextTag, PlainMessage) rejects a two-byte signature for a five-byte message");
        }
    }

    // --- Frozen trivial value-struct return and parameter ---
    //
    // FixedSignature is @frozen with only UInt64 fields — no RequiresMemoryManagement, so it
    // projects to a C# value `struct : ISwiftObject` (not the class-with-buffer that
    // SignatureBlob's String field forces). The old CSM return gate admitted Data, non-frozen,
    // and frozen-WITH-memory struct returns but rejected this pure-value shape, so
    // FrozenSignatureNamespace.Sign emitted only an uncallable open-generic SB0001 stub. The
    // matching gap on the param side: a frozen-trivial value struct as a non-generic argument
    // (IsValidSignature's first parameter) was not passable. These tests pin both halves —
    // the indirect-result return marshals via GetSwiftTypeSize/MarshalFromSwift, and the param
    // crosses pinned as (IntPtr)(&v) → assumingMemoryBound(to:).pointee.
    //
    // Known answer for message bytes {1,2,3}: sum=6, xor=0 (1^2^3), count=3, w3 = sum*31+xor = 186.

    public void TestFrozenSignature_Sign_ByteArrayAndData_KnownAnswer()
    {
        FixedSignature sig = FrozenSignatureNamespace.Sign(new byte[] { 1, 2, 3 });
        AssertEqual(6UL, sig.W0, "Sign(byte[]) W0 (sum) must round-trip the value-struct return");
        AssertEqual(0UL, sig.W1, "Sign(byte[]) W1 (xor) must round-trip");
        AssertEqual(3UL, sig.W2, "Sign(byte[]) W2 (count) must round-trip");
        AssertEqual(186UL, sig.W3, "Sign(byte[]) W3 (sum*31+xor) must round-trip");

        var data = global::Swift.Foundation.Data.FromByteArray(new byte[] { 1, 2, 3 });
        FixedSignature dataSignature = FrozenSignatureNamespace.Sign(data);
        AssertEqual(6UL, dataSignature.W0, "Sign(Data) W0 (sum) must round-trip the value-struct return");
        AssertEqual(0UL, dataSignature.W1, "Sign(Data) W1 (xor) must round-trip");
        AssertEqual(3UL, dataSignature.W2, "Sign(Data) W2 (count) must round-trip");
        AssertEqual(186UL, dataSignature.W3, "Sign(Data) W3 must round-trip");
    }

    public void TestFrozenSignature_Sign_DistinctMessages_ProduceDistinctSignatures()
    {
        // Observability: distinct inputs must yield distinct value-struct returns. A
        // result-pointer regression (never writing the indirect result) would make both equal.
        FixedSignature a = FrozenSignatureNamespace.Sign(new byte[] { 1, 2, 3 });
        FixedSignature b = FrozenSignatureNamespace.Sign(new byte[] { 9, 9 });
        // {9,9}: sum=18, xor=0, count=2, w3=18*31=558.
        AssertEqual(18UL, b.W0, "Sign({9,9}) W0 (sum) must reflect the actual input bytes");
        AssertEqual(2UL, b.W2, "Sign({9,9}) W2 (count) must reflect the actual input length");
        if (a.W0 == b.W0 && a.W2 == b.W2 && a.W3 == b.W3)
            throw new AssertionException(
                "Sign of distinct messages produced identical signatures — indirect result not written per call");
    }

    public void TestFrozenSignature_Verify_ConstructedAndWrongSignatures()
    {
        // Part B: a C#-CONSTRUCTED FixedSignature crosses as a non-generic frozen-trivial value
        // param. IsValidSignature recomputes Sign(message) Swift-side and compares fields, so a
        // correct round-trip proves the struct's bytes (6,0,3,186) survive the pin-and-pass.
        var sig = new FixedSignature(6, 0, 3, 186);
        AssertTrue(FrozenSignatureNamespace.IsValidSignature(sig, new byte[] { 1, 2, 3 }),
            "IsValidSignature(byte[] message) accepts the matching C#-constructed FixedSignature");

        // Part B negative: a value-struct param whose bytes do NOT match the recomputed signature
        // must verify false — guards against the param being read as garbage/zeroed (which could
        // spuriously match an all-zero recompute).
        var wrong = new FixedSignature(1, 2, 3, 4);
        AssertFalse(FrozenSignatureNamespace.IsValidSignature(wrong, new byte[] { 1, 2, 3 }),
            "IsValidSignature(byte[] message) rejects the mismatched C#-constructed FixedSignature");
    }

    public void TestFrozenSignature_SignThenVerify_RoundTrip()
    {
        // Part A + Part B end-to-end: take the value struct Sign RETURNS and pass it straight
        // back as the value-struct PARAM. Exercises both the return-marshal and pin-and-pass
        // paths on the same bytes with no C# reconstruction in between.
        var data = global::Swift.Foundation.Data.FromByteArray(new byte[] { 7, 8, 9, 10 });
        FixedSignature produced = FrozenSignatureNamespace.Sign(data);
        var verifyData = global::Swift.Foundation.Data.FromByteArray(new byte[] { 7, 8, 9, 10 });
        if (!FrozenSignatureNamespace.IsValidSignature(produced, verifyData))
            throw new AssertionException(
                "Sign-then-verify round-trip — Sign's value-struct return must verify against the same message");
    }
}
