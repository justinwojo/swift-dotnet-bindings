// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.FoundationInterop;

/// <summary>
/// <c>byte[] ToArray()</c> on value types whose bytes Swift exposes only through
/// <c>ContiguousBytes.withUnsafeBytes</c>: a resilient struct over an opaque payload, a closed
/// instance of a generic struct (an authentication code generic over its hash function has this
/// shape), and a frozen struct projected over a buffer. Each must hand back exactly the bytes the
/// Swift value holds, including none, and refuse a disposed value.
/// </summary>
public class ContiguousBytesExportTests : TestBase
{
    public ContiguousBytesExportTests(TestResults results) : base(results) { }

    public void TestResilientStruct_ToArray_CopiesItsBytes()
    {
        using var block = new ByteBlock(count: 5, seed: 250);
        var bytes = block.ToArray();
        AssertEqual(5, bytes.Length, "ByteBlock: length");
        AssertEqual("FA-FB-FC-FD-FE", System.BitConverter.ToString(bytes), "ByteBlock: bytes");
    }

    public void TestResilientStruct_ToArray_LargeAndEmpty()
    {
        using var large = new ByteBlock(count: 70_000, seed: 3);
        var bytes = large.ToArray();
        AssertEqual(70_000, bytes.Length, "70,000-byte block: length");
        AssertEqual(3, (int)bytes[0], "70,000-byte block: first byte");
        AssertEqual((3 + 69_999) % 256, (int)bytes[69_999], "70,000-byte block: last byte");

        using var empty = new ByteBlock(count: 0, seed: 1);
        AssertEqual(0, empty.ToArray().Length, "an empty block copies no bytes");
    }

    public void TestClosedGenericStruct_ToArray_CopiesItsBytes()
    {
        using var tag = ByteSealer.SealXor(new byte[] { 0x00, 0xFF, 0x5A });
        var bytes = tag.ToArray();
        AssertEqual("5A-A5-00-5A", System.BitConverter.ToString(bytes), "SealedTag<XorByteHasher>: bytes");
        AssertEqual((int)tag.Count, bytes.Length, "SealedTag<XorByteHasher>: length matches Swift's count");
    }

    public void TestClosedGenericStruct_ToArray_FeedsAContiguousBytesVerifier()
    {
        var input = new byte[] { 0x10, 0x20 };
        using var tag = ByteSealer.SealXor(input);
        AssertTrue(ByteSealer.VerifyXor(tag.ToArray(), input), "a tag's bytes verify against its input");
        AssertFalse(ByteSealer.VerifyXor(tag.ToArray(), new byte[] { 0x10, 0x21 }), "and not against other bytes");
    }

    public void TestFrozenBufferStruct_ToArray_CopiesItsBytes()
    {
        using var box = new FrozenByteBox(new byte[] { 9, 8, 7 });
        AssertEqual("09-08-07", System.BitConverter.ToString(box.ToArray()), "FrozenByteBox: bytes");
    }

    public void TestToArray_ReturnsAnIndependentCopy()
    {
        using var block = new ByteBlock(count: 3, seed: 1);
        var first = block.ToArray();
        first[0] = 99;
        AssertEqual(1, (int)block.ToArray()[0], "writing to a returned array does not reach the Swift value");
    }

    public void TestToArray_OnDisposedValue_Throws()
    {
        var block = new ByteBlock(count: 3, seed: 1);
        block.Dispose();
        AssertThrows<System.ObjectDisposedException>(() => block.ToArray(), "ToArray on a disposed value");
    }
}
