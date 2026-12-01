// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.CryptoKit;
using Swift.Runtime;

namespace RuntimeTestsApp.AppleSupplement;

/// <summary>
/// End-to-end fixture for the hand-rolled members of the supplement's ECDSA signature types
/// (<c>P256</c>, <c>P384</c> and <c>P521</c> <c>Signing.ECDSASignature</c>, in
/// Sources/CryptoKit/ECDSASignature.cs of Swift.Bindings.Apple). The generator ships each as a
/// value-witness handle; the partials add the raw and DER representations and the factories that
/// rebuild a signature from either, through the SBW_*_ECDSASignature_* @_cdecl shims in
/// <c>SBApple.xcframework</c>. Without them a signature could not leave the process (a JWT ES256
/// token, a WebAuthn assertion) or come back into it.
/// </summary>
/// <remarks>
/// The expected DER is computed here from the raw bytes (an ASN.1 SEQUENCE of two minimal
/// INTEGERs), so a representation read back from CryptoKit is checked against the encoding, not
/// against itself. Each curve's raw value puts a zero first in r and a high bit first in s, the two
/// cases where DER differs from the raw scalar bytes, and P-521's 132 bytes need a long-form length.
/// </remarks>
public class ECDSASignatureTests : TestBase
{
    public ECDSASignatureTests(TestResults results) : base(results) { }

    public void TestP256_RawAndDerRoundTrip()
    {
        var raw = Raw(32);
        using var fromRaw = P256.Signing.ECDSASignature.FromRawRepresentation(raw);
        AssertBytes(raw, fromRaw.RawRepresentation, "P256 raw read back");
        AssertBytes(Der(raw), fromRaw.DerRepresentation, "P256 DER of the raw value");

        using var fromDer = P256.Signing.ECDSASignature.FromDerRepresentation(Der(raw));
        AssertBytes(raw, fromDer.RawRepresentation, "P256 raw of the DER value");
    }

    public void TestP384_RawAndDerRoundTrip()
    {
        var raw = Raw(48);
        using var fromRaw = P384.Signing.ECDSASignature.FromRawRepresentation(raw);
        AssertBytes(raw, fromRaw.RawRepresentation, "P384 raw read back");
        AssertBytes(Der(raw), fromRaw.DerRepresentation, "P384 DER of the raw value");

        using var fromDer = P384.Signing.ECDSASignature.FromDerRepresentation(Der(raw));
        AssertBytes(raw, fromDer.RawRepresentation, "P384 raw of the DER value");
    }

    public void TestP521_RawAndDerRoundTrip()
    {
        var raw = Raw(66);
        using var fromRaw = P521.Signing.ECDSASignature.FromRawRepresentation(raw);
        AssertBytes(raw, fromRaw.RawRepresentation, "P521 raw read back");
        AssertBytes(Der(raw), fromRaw.DerRepresentation, "P521 DER of the raw value");

        using var fromDer = P521.Signing.ECDSASignature.FromDerRepresentation(Der(raw));
        AssertBytes(raw, fromDer.RawRepresentation, "P521 raw of the DER value");
    }

    public void TestP256_SetRawRepresentation_ReplacesTheSignature()
    {
        using var signature = P256.Signing.ECDSASignature.FromRawRepresentation(Raw(32));
        var replacement = new byte[64];
        for (var i = 0; i < replacement.Length; i++)
            replacement[i] = (byte)(0x41 + i);

        signature.RawRepresentation = replacement;
        AssertBytes(replacement, signature.RawRepresentation, "raw after the setter");
        AssertBytes(Der(replacement), signature.DerRepresentation, "DER follows the new raw bytes");
    }

    public void TestWrongLengthRaw_ThrowsSwiftError()
    {
        // A P-256 raw signature is exactly 64 bytes; Swift throws and the shim initializes nothing.
        AssertThrows<SwiftException>(() => P256.Signing.ECDSASignature.FromRawRepresentation(new byte[10]),
            "a 10-byte raw P256 signature is refused");
        AssertThrows<SwiftException>(() => P384.Signing.ECDSASignature.FromRawRepresentation(Raw(32)),
            "a P256-sized raw value is not a P384 signature");
    }

    public void TestMalformedDer_ThrowsSwiftError()
    {
        AssertThrows<SwiftException>(() => P256.Signing.ECDSASignature.FromDerRepresentation(new byte[] { 0x30, 0x03, 0x02, 0x01 }),
            "a truncated DER sequence is refused");
        AssertThrows<SwiftException>(() => P521.Signing.ECDSASignature.FromDerRepresentation(ReadOnlySpan<byte>.Empty),
            "empty DER is refused");
    }

    public void TestDisposedSignature_Throws()
    {
        var signature = P384.Signing.ECDSASignature.FromRawRepresentation(Raw(48));
        signature.Dispose();
        AssertThrows<ObjectDisposedException>(() => { _ = signature.DerRepresentation; },
            "a disposed signature has no representation");
    }

    // r = 00 01 02 …, s = 80 81 82 … (each `scalarLength` bytes).
    private static byte[] Raw(int scalarLength)
    {
        var raw = new byte[scalarLength * 2];
        for (var i = 0; i < scalarLength; i++)
        {
            raw[i] = (byte)i;
            raw[scalarLength + i] = (byte)(0x80 + i);
        }
        return raw;
    }

    private static byte[] Der(byte[] raw)
    {
        var half = raw.Length / 2;
        var content = Integer(raw.AsSpan(0, half)).Concat(Integer(raw.AsSpan(half))).ToArray();
        return [0x30, .. Length(content.Length), .. content];
    }

    private static byte[] Integer(ReadOnlySpan<byte> scalar)
    {
        var start = 0;
        while (start < scalar.Length - 1 && scalar[start] == 0)
            start++;
        var magnitude = scalar[start..].ToArray();
        byte[] value = (magnitude[0] & 0x80) != 0 ? [0x00, .. magnitude] : magnitude;
        return [0x02, .. Length(value.Length), .. value];
    }

    private static byte[] Length(int length) => length switch
    {
        < 0x80 => [(byte)length],
        _ => [0x81, (byte)length],
    };

    private void AssertBytes(byte[] expected, byte[] actual, string message)
        => AssertEqual(Convert.ToHexString(expected), Convert.ToHexString(actual), message);
}
