// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;
using Data = global::Swift.Foundation.Data;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// End-to-end concrete specialization for DataProtocol and ContiguousBytes.
/// Typed calls cover both Foundation.Data and byte[] carrier overloads.
/// </summary>
public class CsmDataProtocolTests : TestBase
{
    public CsmDataProtocolTests(TestResults results) : base(results) { }

    public void TestDataHasher_Update_ByteArray()
    {
        var hasher = new DataHasher();
        hasher.Update(new byte[] { 1, 2, 3, 4, 5 });

        AssertEqual(5, (int)hasher.Count, "Update(byte[]): count");
        AssertEqual(15UL, hasher.Checksum, "Update(byte[]): checksum");
        AssertEqual(true, (bool)hasher.HasSeenBytes, "Update(byte[]): nonempty input");
        AssertEqual(1, (int)hasher.FirstByte, "Update(byte[]): leading byte");
        AssertEqual(5, (int)hasher.LastByte, "Update(byte[]): trailing byte");
    }

    public void TestDataHasher_Update_Data()
    {
        var hasher = new DataHasher();
        using var data = Data.FromByteArray(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD });
        hasher.Update(data);

        AssertEqual(4, (int)hasher.Count, "Update(Data): count");
        AssertEqual(0x30EUL, hasher.Checksum, "Update(Data): checksum");
        AssertEqual(true, (bool)hasher.HasSeenBytes, "Update(Data): nonempty input");
        AssertEqual(0xAA, (int)hasher.FirstByte, "Update(Data): leading byte");
        AssertEqual(0xDD, (int)hasher.LastByte, "Update(Data): trailing byte");
    }

    public void TestDataHasher_Update_Mixed()
    {
        var hasher = new DataHasher();
        hasher.Update(Array.Empty<byte>());
        AssertEqual(0, (int)hasher.Count, "Update(empty byte[]): count");
        AssertEqual(0UL, hasher.Checksum, "Update(empty byte[]): checksum");

        hasher.Update(new byte[] { 1, 2, 3 });
        using var data = Data.FromByteArray(new byte[] { 4, 5, 6 });
        hasher.Update(data);
        AssertEqual(6, (int)hasher.Count, "Update(byte[] then Data): accumulated count");
        AssertEqual(21UL, hasher.Checksum, "Update(byte[] then Data): accumulated checksum");
    }

    public void TestContiguousBytesConsumer_Consume_Data()
    {
        var dataConsumer = new ContiguousBytesConsumer();
        using var data = Data.FromByteArray(new byte[] { 0xF0, 0x0F });
        dataConsumer.Consume(data);
        AssertEqual(2, (int)dataConsumer.BytesConsumed, "Consume(Data): byte count");
        AssertEqual(true, (bool)dataConsumer.HasSeenBytes, "Consume(Data): nonempty input");
        AssertEqual(0xF0, (int)dataConsumer.FirstByte, "Consume(Data): leading byte");

        var arrayConsumer = new ContiguousBytesConsumer();
        arrayConsumer.Consume(new byte[] { 0x12, 0x34, 0x56 });
        AssertEqual(3, (int)arrayConsumer.BytesConsumed, "Consume(byte[]): byte count");
        AssertEqual(true, (bool)arrayConsumer.HasSeenBytes, "Consume(byte[]): nonempty input");
        AssertEqual(0x12, (int)arrayConsumer.FirstByte, "Consume(byte[]): leading byte");
    }

    public void TestMultiPATCombiner_DataData()
    {
        var combiner = new MultiPATCombiner();
        using var first = Data.FromByteArray(new byte[] { 1, 2, 3 });
        using var second = Data.FromByteArray(new byte[] { 4, 5 });
        AssertEqual(5, (int)combiner.CombinedCount(first, second), "CombinedCount(Data, Data)");
        AssertEqual(7, (int)combiner.CombinedCount(first, new byte[] { 4, 5, 6, 7 }),
            "CombinedCount(Data, byte[])");

        using var third = Data.FromByteArray(new byte[] { 3, 4, 5 });
        AssertEqual(5, (int)combiner.CombinedCount(new byte[] { 1, 2 }, third),
            "CombinedCount(byte[], Data)");
        AssertEqual(3, (int)combiner.CombinedCount(new byte[] { 1 }, new byte[] { 2, 3 }),
            "CombinedCount(byte[], byte[])");
    }

    public void TestKeywordNamedBytesCounter_ByteArrayAndData()
    {
        var counter = new KeywordNamedBytesCounter();
        AssertEqual(4, (int)counter.Count(@for: new byte[] { 1, 2, 3, 4 }), "Count(byte[] @for)");
        using var data = Data.FromByteArray(new byte[] { 5, 6 });
        AssertEqual(2, (int)counter.Count(@for: data), "Count(Data @for)");
        AssertEqual(7, (int)counter.Count(new byte[] { 1, 2, 3 }, 4), "Count(byte[] @for, nint _pfor)");
    }

    public void TestBytesNamespace_CountBytes_ByteArray()
    {
        using var data = Data.FromByteArray(new byte[] { 10, 20, 30 });
        AssertEqual(5, (int)BytesNamespace.CountBytes(new byte[] { 1, 2, 3, 4, 5 }), "CountBytes(byte[])");
        AssertEqual(3, (int)BytesNamespace.CountBytes(data), "CountBytes(Data)");
        AssertEqual(0, (int)BytesNamespace.CountBytes(Array.Empty<byte>()), "CountBytes(empty byte[])");
    }

    public void TestBytesNamespace_FirstByteOrZero_ByteArray()
    {
        using var data = Data.FromByteArray(new byte[] { 0x7F, 0x01 });
        using var empty = Data.FromByteArray(Array.Empty<byte>());
        AssertEqual(0xAB, (int)BytesNamespace.FirstByteOrZero(new byte[] { 0xAB, 0xCD }),
            "FirstByteOrZero(byte[])");
        AssertEqual(0x7F, (int)BytesNamespace.FirstByteOrZero(data), "FirstByteOrZero(Data)");
        AssertEqual(0, (int)BytesNamespace.FirstByteOrZero(Array.Empty<byte>()), "FirstByteOrZero(empty byte[])");
        AssertEqual(0, (int)BytesNamespace.FirstByteOrZero(empty), "FirstByteOrZero(empty Data)");
    }

    // Non-throwing enum and class results exercise their own native return paths.
    public void TestBytesNamespace_ClassifyBytesNoThrow_Empty()
    {
        using var small = Data.FromByteArray(new byte[] { 1, 2, 3 });
        AssertEqual(BytesKind.Empty, BytesNamespace.ClassifyBytesNoThrow(Array.Empty<byte>()),
            "ClassifyBytesNoThrow(empty byte[])");
        AssertEqual(BytesKind.Small, BytesNamespace.ClassifyBytesNoThrow(small), "ClassifyBytesNoThrow(small Data)");
        AssertEqual(BytesKind.Large, BytesNamespace.ClassifyBytesNoThrow(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 }),
            "ClassifyBytesNoThrow(large byte[])");
    }

    public void TestBytesNamespace_DescribeBytesNoThrow_ByteArray()
    {
        using var report = BytesNamespace.DescribeBytesNoThrow(new byte[] { 0x7F, 0x2A, 0x03 });
        AssertEqual(3, (int)report.ByteCount, "DescribeBytesNoThrow(byte[]): count");
        AssertEqual(0x7F, (int)report.FirstByte, "DescribeBytesNoThrow(byte[]): leading byte");

        using var empty = BytesNamespace.DescribeBytesNoThrow(Array.Empty<byte>());
        AssertEqual(0, (int)empty.ByteCount, "DescribeBytesNoThrow(empty byte[]): count");
        AssertEqual(0, (int)empty.FirstByte, "DescribeBytesNoThrow(empty byte[]): sentinel");
    }

    public void TestThrowingBytes_CountBytesOrThrow_Success_ByteArray()
    {
        using var data = Data.FromByteArray(new byte[] { 1, 2, 3, 4 });
        AssertEqual(3, (int)ThrowingBytesNamespace.CountBytesOrThrow(new byte[] { 1, 2, 3 }),
            "CountBytesOrThrow(byte[])");
        AssertEqual(4, (int)ThrowingBytesNamespace.CountBytesOrThrow(data), "CountBytesOrThrow(Data)");
    }

    public void TestThrowingBytes_LocalizedDescription_PrimitiveInt()
    {
        using var empty = Data.FromByteArray(Array.Empty<byte>());
        AssertSwiftError(() => ThrowingBytesNamespace.CountBytesOrThrow(Array.Empty<byte>()),
            "BytesValidationError.empty", "CountBytesOrThrow(empty byte[])");
        AssertSwiftError(() => ThrowingBytesNamespace.CountBytesOrThrow(empty),
            "BytesValidationError.empty", "CountBytesOrThrow(empty Data)");
    }

    public void TestThrowingBytes_FitsWithin_ReturnsBooleanOrThrows()
    {
        AssertEqual(true, ThrowingBytesNamespace.FitsWithin(new byte[] { 1, 2, 3 }, 10),
            "FitsWithin(3 bytes, limit 10)");
        AssertEqual(false, ThrowingBytesNamespace.FitsWithin(new byte[] { 1, 2, 3, 4, 5 }, 2),
            "FitsWithin(5 bytes, limit 2)");
        AssertSwiftError(() => ThrowingBytesNamespace.FitsWithin(new byte[0x1001], 0x10000),
            "BytesValidationError.tooLarge(4097)", "FitsWithin(4097 bytes)");
    }

    public void TestThrowingBytes_LocalizedDescription_Void()
    {
        ThrowingBytesNamespace.AssertNonEmpty(new byte[] { 42 });
        using var empty = Data.FromByteArray(Array.Empty<byte>());
        AssertSwiftError(() => ThrowingBytesNamespace.AssertNonEmpty(Array.Empty<byte>()),
            "BytesValidationError.empty", "AssertNonEmpty(empty byte[])");
        AssertSwiftError(() => ThrowingBytesNamespace.AssertNonEmpty(empty),
            "BytesValidationError.empty", "AssertNonEmpty(empty Data)");
    }

    public void TestThrowingBytes_MakeBytesSummary_Success()
    {
        using var summary = ThrowingBytesNamespace.MakeBytesSummary(new byte[] { 0x01, 0x02, 0x04 });
        AssertEqual(3, (int)summary.Count, "MakeBytesSummary(byte[]): count");
        AssertEqual(0x07, (int)summary.Xor, "MakeBytesSummary(byte[]): XOR");

        using var empty = Data.FromByteArray(Array.Empty<byte>());
        AssertSwiftError(() => ThrowingBytesNamespace.MakeBytesSummary(Array.Empty<byte>()),
            "BytesValidationError.empty", "MakeBytesSummary(empty byte[])");
        AssertSwiftError(() => ThrowingBytesNamespace.MakeBytesSummary(empty),
            "BytesValidationError.empty", "MakeBytesSummary(empty Data)");
    }

    public void TestThrowingBytes_ClassifyBytes_Empty()
    {
        using var large = Data.FromByteArray(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 });
        AssertEqual(BytesKind.Empty, ThrowingBytesNamespace.ClassifyBytes(Array.Empty<byte>()),
            "ClassifyBytes(empty byte[])");
        AssertEqual(BytesKind.Small, ThrowingBytesNamespace.ClassifyBytes(new byte[] { 1, 2, 3 }),
            "ClassifyBytes(small byte[])");
        AssertEqual(BytesKind.Large, ThrowingBytesNamespace.ClassifyBytes(large), "ClassifyBytes(large Data)");
        AssertSwiftError(() => ThrowingBytesNamespace.ClassifyBytes(new byte[0x1001]),
            "BytesValidationError.tooLarge(4097)", "ClassifyBytes(4097 bytes)");
    }

    public void TestThrowingBytes_DescribeBytes_Success()
    {
        using var report = ThrowingBytesNamespace.DescribeBytes(new byte[] { 0x2A, 0x55, 0x77 });
        AssertEqual(3, (int)report.ByteCount, "DescribeBytes(byte[]): count");
        AssertEqual(0x2A, (int)report.FirstByte, "DescribeBytes(byte[]): leading byte");
        AssertSwiftError(() => ThrowingBytesNamespace.DescribeBytes(Array.Empty<byte>()),
            "BytesValidationError.empty", "DescribeBytes(empty byte[])");
    }

    public void TestThrowingByteCollector_AcceptIfSmall_True()
    {
        var collector = new ThrowingByteCollector();
        AssertEqual(true, collector.AcceptIfSmall(new byte[] { 1, 2, 3 }, 10),
            "AcceptIfSmall(3 bytes, limit 10): return");
        AssertEqual(3, (int)collector.BytesSeen, "AcceptIfSmall(3 bytes, limit 10): bytes seen");
        AssertEqual(true, (bool)collector.Accepted, "AcceptIfSmall(3 bytes, limit 10): write-back");

        var emptyCollector = new ThrowingByteCollector();
        using var empty = Data.FromByteArray(Array.Empty<byte>());
        AssertEqual(false, emptyCollector.AcceptIfSmall(empty, 10), "AcceptIfSmall(empty Data): return");
        AssertEqual(0, (int)emptyCollector.BytesSeen, "AcceptIfSmall(empty Data): bytes seen");
    }

    public void TestThrowingByteCollector_AcceptIfSmall_Throws()
    {
        var collector = new ThrowingByteCollector();
        AssertThrows<SwiftException>(
            () => collector.AcceptIfSmall(new byte[] { 1, 2, 3, 4, 5 }, 2),
            "AcceptIfSmall(5 bytes, limit 2): the mutating Bool-return overload must propagate the Swift error");
    }

    public void TestThrowingItem_ValidateAndReturn_SongItem_Success()
    {
        using var song = new SongItem();
        using var album = new AlbumItem();
        using var artist = new ArtistItem();
        using var returnedSong = ThrowingItemNamespace.ValidateAndReturn(song, true);
        using var returnedAlbum = ThrowingItemNamespace.ValidateAndReturn(album, true);
        using var returnedArtist = ThrowingItemNamespace.ValidateAndReturn(artist, true);
        AssertNotNull(returnedSong, "ValidateAndReturn(SongItem, true): result");
        AssertEqual(typeof(SongItem), returnedSong.GetType(), "ValidateAndReturn(SongItem, true): type");
        AssertNotNull(returnedAlbum, "ValidateAndReturn(AlbumItem, true): result");
        AssertEqual(typeof(AlbumItem), returnedAlbum.GetType(), "ValidateAndReturn(AlbumItem, true): type");
        AssertNotNull(returnedArtist, "ValidateAndReturn(ArtistItem, true): result");
        AssertEqual(typeof(ArtistItem), returnedArtist.GetType(), "ValidateAndReturn(ArtistItem, true): type");

        AssertSwiftError(() => ThrowingItemNamespace.ValidateAndReturn(song, false),
            "BytesValidationError.empty", "ValidateAndReturn(SongItem, false)");
        AssertSwiftError(() => ThrowingItemNamespace.ValidateAndReturn(album, false),
            "BytesValidationError.empty", "ValidateAndReturn(AlbumItem, false)");
        AssertSwiftError(() => ThrowingItemNamespace.ValidateAndReturn(artist, false),
            "BytesValidationError.empty", "ValidateAndReturn(ArtistItem, false)");
    }

    public void TestThrowingItem_ValidateAndReturnTagged_TaggedSearchItem_Success_RoundTripsPayload()
    {
        // The stored id distinguishes an indirect-result copy from a default-initialized value.
        using var item = new TaggedSearchItem(1234u);
        using var roundTripped = ThrowingItemNamespace.ValidateAndReturnTagged(item, true);
        AssertNotNull(roundTripped, "ValidateAndReturnTagged(1234, true): result");
        AssertEqual(typeof(TaggedSearchItem), roundTripped.GetType(), "ValidateAndReturnTagged(1234, true): type");
        AssertEqual(1234u, roundTripped.Id, "ValidateAndReturnTagged(1234, true): payload id");
        AssertSwiftError(() => ThrowingItemNamespace.ValidateAndReturnTagged(item, false),
            "BytesValidationError.empty", "ValidateAndReturnTagged(1234, false)");
    }

    public void TestThrowingBytes_SealLengthWithKey_ByteArray_RoundTrip()
    {
        // Swift must read the non-frozen key's stored bit count through its value buffer.
        using var key256 = new AeadKeyHandle(256);
        using var key128 = new AeadKeyHandle(128);
        using var key192 = new AeadKeyHandle(192);
        using var data = Data.FromByteArray(new byte[] { 9, 9 });
        AssertEqual(260, (int)ThrowingBytesNamespace.SealLengthWithKey(new byte[] { 1, 2, 3, 4 }, key256),
            "SealLengthWithKey(byte[], 256-bit key)");
        AssertEqual(130, (int)ThrowingBytesNamespace.SealLengthWithKey(data, key128),
            "SealLengthWithKey(Data, 128-bit key)");
        AssertEqual(193, (int)ThrowingBytesNamespace.SealLengthWithKey(new byte[] { 1 }, key192),
            "SealLengthWithKey(byte[], 192-bit key)");
        AssertSwiftError(() => ThrowingBytesNamespace.SealLengthWithKey(Array.Empty<byte>(), key256),
            "BytesValidationError.empty", "SealLengthWithKey(empty byte[], 256-bit key)");
    }

    // SealedDataBox (Generics/FrozenBoxInitializers.swift) is a @frozen struct holding only a Data,
    // the shape of an AEAD sealed box; its initializers are generic over DataProtocol. It projects
    // to a C# value struct, and the specializations of those initializers used to be refused for
    // that projection, leaving no way to rebuild a box from bytes received elsewhere.

    public void TestSealedDataBox_FromCombinedBytes_KeepsTheBytes()
    {
        var bytes = new byte[] { 1, 2, 3, 4, 5, 6 };
        using var fromArray = SealedDataBox.FromByteArray(bytes);
        AssertEqual(6, fromArray.Length, "FromByteArray(combined:): length");
        AssertEqual("010203040506", Convert.ToHexString(fromArray.Combined), "FromByteArray(combined:): bytes");

        // The box keeps a copy: the array it was built from no longer backs it once the call returns.
        Array.Fill(bytes, (byte)0xEE);
        AssertEqual("010203040506", Convert.ToHexString(fromArray.Combined), "FromByteArray(combined:): bytes after the source array changed");

        using var data = Data.FromByteArray(new byte[] { 0xA0, 0xA1, 0xA2, 0xA3, 0xA4 });
        using var fromData = SealedDataBox.FromData(data);
        AssertEqual("A0A1A2A3A4", Convert.ToHexString(fromData.Combined), "FromData(combined:): bytes");
    }

    public void TestSealedDataBox_FromParts_JoinsThem()
    {
        using var body = Data.FromByteArray(new byte[] { 3, 4, 5 });
        using var box = SealedDataBox.FromByteArrayData(new byte[] { 1, 2 }, body);
        AssertEqual("0102030405", Convert.ToHexString(box.Combined), "init(header:body:) with byte[] and Data");
    }

    public void TestSealedDataBox_TooShort_ThrowsTheSwiftError()
    {
        AssertSwiftError(() => SealedDataBox.FromByteArray(new byte[] { 1, 2, 3 }),
            "tooShort", "FromByteArray(combined:) of three bytes");
        AssertSwiftError(() => SealedDataBox.FromByteArrayByteArray(new byte[] { 1 }, new byte[] { 2 }),
            "tooShort", "FromByteArrayByteArray(header:body:) of two bytes");
    }

    private static void AssertSwiftError(Action action, string expected, string label)
    {
        try
        {
            action();
        }
        catch (SwiftException error)
        {
            if (error.Message.Contains(expected, StringComparison.Ordinal))
                return;
            throw new AssertionException($"{label}: expected Swift error containing '{expected}', got '{error.Message}'");
        }
        throw new AssertionException($"{label}: expected SwiftException");
    }
}
