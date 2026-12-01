// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Runtime.InteropServices;
using Swift;
using Swift.Runtime;
using Xunit;

namespace BindingsGeneration.Tests;

public static unsafe class MemoryExtensions
{
    /// <summary>
    /// Reads a pointer stored at the given index.
    /// </summary>
    public static IntPtr At(this IntPtr ptr, int index)
    {
        byte* bytePtr = (byte*)ptr.ToPointer();
        return *(IntPtr*)(bytePtr + index * IntPtr.Size);
    }
}

public class SwiftStringTests
{
    [MacOSFact]
    public void Metadata_SizeMatchesSwiftStringsTwoWordLayout()
    {
        var metadata = TypeMetadata.GetTypeMetadataOrThrow<SwiftString>();
        Assert.Equal((nuint)16, metadata.Size);
    }

    [MacOSFact]
    public void ImplicitConversions_PreserveTextInBothDirections()
    {
        using SwiftString fromManaged = "Hello";
        Assert.Equal("Hello", fromManaged.ToString());

        using var fromNative = new SwiftString("World");
        string value = fromNative;
        Assert.Equal("World", value);
    }

    [Fact]
    public void ImplicitConversions_RejectNullInBothDirections()
    {
        foreach (var (direction, convert) in new (string, Action)[]
        {
            ("string to SwiftString", () => { SwiftString _ = (string)null!; }),
            ("SwiftString to string", () => { string _ = (SwiftString)null!; }),
        })
        {
            var error = Record.Exception(convert);
            Assert.True(error?.GetType() == typeof(ArgumentNullException),
                $"{direction}: expected ArgumentNullException, got {error}.");
        }
    }

    [Fact]
    public void Buffer_SizeIsExactlyTwoNintWords()
    {
        // Guard invariant: SwiftString.Buffer ABI decomposition in PInvokeEmitter assumes
        // Buffer is exactly two nint-sized words (matching Swift String's two-Int layout).
        Assert.Equal(2 * IntPtr.Size, Marshal.SizeOf<SwiftString.Buffer>());
    }
}
