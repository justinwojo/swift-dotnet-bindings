// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// A managed <c>byte[]</c> handed to a member generic over DataProtocol or ContiguousBytes that
/// keeps its argument (Generics/RetainedByteArguments.swift). Swift owns what it keeps, so the
/// kept bytes must not follow the array after the call returns: not when the caller reuses the
/// array, and not when the collector moves or frees it.
/// </summary>
public class CsmRetainedBytesTests : TestBase
{
    public CsmRetainedBytesTests(TestResults results) : base(results) { }

    // Past Data's inline threshold, so a wrapper that wrapped the array without copying would
    // hand Swift a Data over the array's own memory rather than an inline copy of it.
    private const int PayloadLength = 1024;

    private static byte[] MakePayload()
    {
        var bytes = new byte[PayloadLength];
        for (int i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)(i % 251 + 1);
        return bytes;
    }

    private static long Checksum(byte[] bytes)
    {
        long sum = 0;
        foreach (var b in bytes)
            sum += b;
        return sum;
    }

    /// <summary>Allocates over the space a collection frees and compacts the heap, twice.</summary>
    private static void CompactAndReuseHeap()
    {
        for (int round = 0; round < 2; round++)
        {
            var filler = new List<byte[]>();
            for (int i = 0; i < 2048; i++)
            {
                var block = new byte[PayloadLength];
                Array.Fill(block, (byte)0xEE);
                filler.Add(block);
            }
            filler.Clear();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    public void TestKeep_ByteArray_KeptBytesDoNotFollowTheArray()
    {
        var source = MakePayload();
        var expected = Checksum(source);
        var keeper = new RetainedBytesKeeper();
        keeper.Keep(source);

        AssertEqual(PayloadLength, (int)keeper.KeptCount, "Keep(byte[]): count");
        AssertEqual(expected, (long)keeper.KeptChecksum, "Keep(byte[]): checksum right after the call");

        // The caller reuses its array: what Swift kept must be its own bytes.
        Array.Fill(source, (byte)0);
        AssertEqual(expected, (long)keeper.KeptChecksum, "Keep(byte[]): checksum after the source array was cleared");

        source = null!;
        CompactAndReuseHeap();
        AssertEqual(expected, (long)keeper.KeptChecksum, "Keep(byte[]): checksum after the array was dropped and the heap compacted");
    }

    public void TestKeepContiguous_ByteArray_KeptBytesDoNotFollowTheArray()
    {
        var source = MakePayload();
        var expected = Checksum(source);
        var keeper = new RetainedBytesKeeper();
        keeper.KeepContiguous(source);

        AssertEqual(expected, (long)keeper.KeptContiguousChecksum, "KeepContiguous(byte[]): checksum right after the call");

        Array.Fill(source, (byte)0);
        AssertEqual(expected, (long)keeper.KeptContiguousChecksum, "KeepContiguous(byte[]): checksum after the source array was cleared");

        source = null!;
        CompactAndReuseHeap();
        AssertEqual(expected, (long)keeper.KeptContiguousChecksum, "KeepContiguous(byte[]): checksum after the array was dropped and the heap compacted");
    }

    public void TestInitRetaining_ByteArray_KeptBytesDoNotFollowTheArray()
    {
        var source = MakePayload();
        var expected = Checksum(source);
        using var keeper = RetainedBytesKeeper.FromByteArray(source);

        AssertEqual(expected, (long)keeper.KeptChecksum, "init(retaining: byte[]): checksum right after the call");

        Array.Fill(source, (byte)0);
        AssertEqual(expected, (long)keeper.KeptChecksum, "init(retaining: byte[]): checksum after the source array was cleared");

        source = null!;
        CompactAndReuseHeap();
        AssertEqual(expected, (long)keeper.KeptChecksum, "init(retaining: byte[]): checksum after the array was dropped and the heap compacted");
    }
}
