// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Runtime.InteropServices;
using Swift;
using Swift.Runtime;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// <see cref="IndirectEnumPayload.TakeFromBox"/> against a real Swift heap box: the payload comes out
/// of the box (not the box pointer the enum stores), as an owned copy, and the box reference the
/// projected enum held is released exactly once.
/// </summary>
public unsafe class IndirectEnumPayloadTests
{
    [StructLayout(LayoutKind.Sequential)]
    private struct BoxPair
    {
        public IntPtr Object;
        public IntPtr Buffer;
    }

    [DllImport("/usr/lib/swift/libswiftCore.dylib")]
    private static extern BoxPair swift_allocBox(TypeMetadata type);

    [DllImport("/usr/lib/swift/libswiftCore.dylib")]
    private static extern IntPtr swift_retain(IntPtr heapObject);

    [DllImport("/usr/lib/swift/libswiftCore.dylib")]
    private static extern void swift_release(IntPtr heapObject);

    [DllImport("/usr/lib/swift/libswiftCore.dylib")]
    private static extern nuint swift_retainCount(IntPtr heapObject);

    [MacOSFact]
    public void TakeFromBox_CopiesTheBoxedScalarAndReleasesTheEnumsReference()
    {
        var metadata = TypeMetadata.GetTypeMetadataOrThrow<nint>();
        var box = swift_allocBox(metadata);
        try
        {
            *(nint*)box.Buffer = 4242;
            // The projected enum copy owns one reference of its own beside the test's.
            swift_retain(box.Object);
            var before = swift_retainCount(box.Object);
            IntPtr projectedEnum = box.Object;
            nint payload = 0;

            IndirectEnumPayload.TakeFromBox(&projectedEnum, &payload, metadata);

            Assert.Equal((nint)4242, payload);
            Assert.Equal(before - 1, swift_retainCount(box.Object));
        }
        finally
        {
            swift_release(box.Object);
        }
    }

    [MacOSFact]
    public void TakeFromBox_HandsOutACopyThatOutlivesTheBox()
    {
        var stringMetadata = TypeMetadata.GetTypeMetadataOrThrow<SwiftString>();
        var box = swift_allocBox(stringMetadata);
        const string text = "a boxed string long enough to be stored out of line";
        var boxed = new Span<byte>((void*)box.Buffer, (int)stringMetadata.Size);
        Swift.Runtime.InteropServices.SwiftMarshal.MarshalToSwift(new SwiftString(text), ref boxed);
        IntPtr projectedEnum = box.Object;
        byte* payload = stackalloc byte[(int)stringMetadata.Size];

        // The projected copy's reference is the box's only one: taking the payload frees the box
        // and its own copy of the string, and the copy handed out must still be whole.
        IndirectEnumPayload.TakeFromBox(&projectedEnum, payload, stringMetadata);

        var copy = Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwift<SwiftString>(new IntPtr(payload));
        Assert.Equal(text, copy.ToString());
    }
}
