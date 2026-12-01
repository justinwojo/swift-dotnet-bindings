// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;
using Data = global::Swift.Foundation.Data;
using SigningKey = SwiftBindingsTestLib.LabeledKeyCurve.Signing.LabeledSigningKey;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Generic initializers of <c>LabeledKeyCurve.Signing.LabeledSigningKey</c> that differ only by their
/// argument label (<c>x963Representation:</c>, <c>rawRepresentation:</c>, <c>derRepresentation:</c>,
/// <c>data:</c>) all close to one <c>From&lt;Conformer&gt;</c> factory per byte conformer. The
/// first-declared x963 initializer keeps <c>FromByteArray</c> / <c>FromData</c>; each later one is
/// reachable under a factory named by its labels. Every key records which Swift initializer built
/// it, so a factory bound to the wrong initializer fails here, and the length checks make the
/// wrong decoder throw, as a raw key handed to an x963 decoder does.
/// </summary>
public class CsmLabelOnlyInitSiblingsTests : TestBase
{
    public CsmLabelOnlyInitSiblingsTests(TestResults results) : base(results) { }

    public void TestFirstDeclaredInitializer_KeepsConformerNamedFactory()
    {
        using var fromArray = SigningKey.FromByteArray(new byte[] { 1, 2, 3 });
        AssertEqual(1, (int)fromArray.Encoding, "FromByteArray binds init(x963Representation:)");
        AssertEqual(6, (int)fromArray.Checksum, "FromByteArray: checksum");

        using var data = Data.FromByteArray(new byte[] { 4, 5, 6 });
        using var fromData = SigningKey.FromData(data);
        AssertEqual(1, (int)fromData.Encoding, "FromData binds init(x963Representation:)");
        AssertEqual(15, (int)fromData.Checksum, "FromData: checksum");
    }

    public void TestRawRepresentation_ReachableByLabel()
    {
        using var fromArray = SigningKey.FromRawRepresentation(new byte[] { 7, 8 });
        AssertEqual(2, (int)fromArray.Encoding, "FromRawRepresentation(byte[]) binds init(rawRepresentation:)");
        AssertEqual(15, (int)fromArray.Checksum, "FromRawRepresentation(byte[]): checksum");

        using var data = Data.FromByteArray(new byte[] { 10, 20 });
        using var fromData = SigningKey.FromRawRepresentation(data);
        AssertEqual(2, (int)fromData.Encoding, "FromRawRepresentation(Data) binds init(rawRepresentation:)");
        AssertEqual(30, (int)fromData.Checksum, "FromRawRepresentation(Data): checksum");
    }

    public void TestRawBytes_ThroughTheX963Factory_Throw()
    {
        // The defect this pins: a two-byte raw key handed to the factory the x963 initializer owns
        // reaches the x963 decoder, which refuses it.
        var threw = false;
        try
        {
            using var key = SigningKey.FromByteArray(new byte[] { 7, 8 });
        }
        catch (SwiftException)
        {
            threw = true;
        }
        AssertEqual(true, threw, "FromByteArray of raw-length bytes reaches the x963 decoder and throws");
    }

    public void TestDerRepresentation_ReachableByLabel()
    {
        using var fromArray = SigningKey.FromDerRepresentation(new byte[] { 1, 1, 1, 1 });
        AssertEqual(3, (int)fromArray.Encoding, "FromDerRepresentation(byte[]) binds init(derRepresentation:)");
        AssertEqual(4, (int)fromArray.Checksum, "FromDerRepresentation(byte[]): checksum");
    }

    public void TestDataLabel_ReachableForByteArray()
    {
        // `init(data:)` closes to `FromData(byte[])` under its label; under the Data conformer its
        // label name would be the x963 initializer's `FromData(Data)`, which stays bound to x963.
        using var fromArray = SigningKey.FromData(new byte[] { 9, 9 });
        AssertEqual(5, (int)fromArray.Encoding, "FromData(byte[]) binds init(data:)");
        AssertEqual(18, (int)fromArray.Checksum, "FromData(byte[]): checksum");
    }

    public void TestNonGenericInitializer_StaysAConstructor()
    {
        using var key = new SigningKey("AB");
        AssertEqual(4, (int)key.Encoding, "init(pemRepresentation:)");
        AssertEqual(131, (int)key.Checksum, "init(pemRepresentation:): checksum");
    }
}
