// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Swift;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for the SwiftString wrapper path that routes ToString()/Length
/// through SwiftBindingsRuntime via CallingConvention.Cdecl, avoiding
/// the Mono JIT CallConvSwift assertion crash.
/// </summary>
public class SwiftStringWrapperTests : IClassFixture<WrapperAvailabilityFixture>
{
    private readonly WrapperAvailabilityFixture _fixture;

    public SwiftStringWrapperTests(WrapperAvailabilityFixture fixture)
    {
        _fixture = fixture;
    }

    public static TheoryData<string, string, int> RoundTripCases => new()
    {
        { "empty", "", 0 },
        { "ASCII", "hello", 5 },
        { "emoji grapheme", "Hello 🌍!", 8 },
        { "three-byte UTF-8", "日本語テスト", 6 },
        { "heap-backed string", new string('x', 1000), 1000 },
    };

    [MacOSTheory]
    [MemberData(nameof(RoundTripCases))]
    public void NativeString_RoundTripsAndCountsGraphemes(string name, string input, int count)
    {
        using var str = new SwiftString(input);
        var text = str.ToString();
        var length = str.Length;
        Assert.True(text == input, $"{name}: expected {input}, got {text}.");
        Assert.True(length == count, $"{name}: expected {count} graphemes, got {length}.");
    }

    [MacOSFact]
    public void WrapperEntryPoints_ExportedFromDylib()
    {
        var handle = _fixture.Handle;
        Assert.True(NativeLibrary.TryGetExport(handle, "SBW_SwiftString_ToUtf8", out _),
            "SBW_SwiftString_ToUtf8 should be exported");
        Assert.True(NativeLibrary.TryGetExport(handle, "SBW_SwiftString_GetCount", out _),
            "SBW_SwiftString_GetCount should be exported");
        Assert.True(NativeLibrary.TryGetExport(handle, "SBW_SwiftString_FreeUtf8", out _),
            "SBW_SwiftString_FreeUtf8 should be exported");
        Assert.True(NativeLibrary.TryGetExport(handle, "SBW_SwiftString_Create", out _),
            "SBW_SwiftString_Create should be exported");
        Assert.True(NativeLibrary.TryGetExport(handle, "SBW_SwiftString_Destroy", out _),
            "SBW_SwiftString_Destroy should be exported");
        Assert.True(NativeLibrary.TryGetExport(handle, "SBW_SwiftString_GetMetadata", out _),
            "SBW_SwiftString_GetMetadata should be exported");
    }

    #region EphemeralSwiftString (Finding 56d) by-value fast path

    private static unsafe (nint w0, nint w1) ReadWords(SwiftString.Buffer buffer)
    {
        nint w0 = Unsafe.As<SwiftString.Buffer, nint>(ref buffer);
        nint w1 = Unsafe.Add(ref Unsafe.As<SwiftString.Buffer, nint>(ref buffer), 1);
        return (w0, w1);
    }

    [MacOSFact]
    public void Ephemeral_ShortAscii_TwoWordsMatchHeapPath()
    {
        // The whole point of the fast path: the stack-built buffer must produce the EXACT same two
        // ABI words the heap SwiftString + PayloadBuffer path would hand the @_cdecl wrapper. A short
        // ASCII string uses Swift's inline small-string form, so both words are deterministic from the
        // input bytes — byte-identical across allocations. This is the behavior-preservation proof.
        const string s = "fast-path";

        using var heap = new SwiftString(s);
        var (hw0, hw1) = ReadWords(heap.PayloadBuffer.Buffer);

        using var ephemeral = new SwiftString.EphemeralSwiftString(s);
        var (ew0, ew1) = ReadWords(ephemeral.Buffer);

        Assert.Equal(hw0, ew0);
        Assert.Equal(hw1, ew1);
    }

    [MacOSFact]
    public void Ephemeral_EmptyString_TwoWordsMatchHeapPath()
    {
        using var heap = new SwiftString("");
        var (hw0, hw1) = ReadWords(heap.PayloadBuffer.Buffer);

        using var ephemeral = new SwiftString.EphemeralSwiftString("");
        var (ew0, ew1) = ReadWords(ephemeral.Buffer);

        Assert.Equal(hw0, ew0);
        Assert.Equal(hw1, ew1);
    }

    [MacOSFact]
    public void Ephemeral_UnicodeShort_TwoWordsMatchHeapPath()
    {
        // "héllo" is 6 UTF-8 bytes — still inline small-string form, so deterministic across allocations.
        const string s = "héllo";

        using var heap = new SwiftString(s);
        var (hw0, hw1) = ReadWords(heap.PayloadBuffer.Buffer);

        using var ephemeral = new SwiftString.EphemeralSwiftString(s);
        var (ew0, ew1) = ReadWords(ephemeral.Buffer);

        Assert.Equal(hw0, ew0);
        Assert.Equal(hw1, ew1);
    }

    [MacOSFact]
    public void Ephemeral_DoubleDispose_DoesNotThrow()
    {
        // Dispose releases the +1 (SBW_SwiftString_Destroy) exactly once; a second Dispose is a no-op
        // (the `_created` guard), mirroring the `using`-declaration disposal the emitter relies on.
        var ephemeral = new SwiftString.EphemeralSwiftString("dispose-twice");
        ephemeral.Dispose();
        ephemeral.Dispose();
    }

    [MacOSFact]
    public void Ephemeral_LargeForm_HeapBacked_BuildsAndReleasesOnce()
    {
        // R3-F1: every other Ephemeral test above uses an inline small-string (≤15 UTF-8 bytes),
        // where SBW_SwiftString_Destroy is a no-op (no ARC storage). The over-release-on-copy hazard
        // only bites the LARGE form, which heap-allocates ARC-managed storage that Destroy actually
        // frees. This pins the heap-backed representation through the SAFE single-owner pattern the
        // emitter uses: construct, read the inert two-word `.Buffer`, Dispose exactly once. A 64-char
        // ASCII string is unambiguously large form (>15 bytes), so this exercises a real
        // alloc-then-release ARC cycle and would fault if the fast path mishandled heap-backed storage.
        var large = new string('x', 64);

        nint w0, w1;
        using (var ephemeral = new SwiftString.EphemeralSwiftString(large))
        {
            (w0, w1) = ReadWords(ephemeral.Buffer);
        }

        // A real large-form String was built (the two words are not both zero / not the empty-string
        // representation). We deliberately do NOT compare these words to the heap SwiftString path the
        // way the small-form tests do: for the large form one word is a pointer to independently
        // allocated heap storage, so the words differ by allocation by design — asserting equality
        // would be ABI guesswork. The behavior-preservation proof lives in the inline-form tests; this
        // one proves the heap-backed alloc/Destroy lifecycle is clean.
        Assert.False(w0 == 0 && w1 == 0, "Large-form ephemeral produced an empty/zero two-word value");
    }

    // NOTE: there is intentionally NO live "copy then Dispose both" test (`var b = a; b.Dispose();
    // a.Dispose();`). On a large-form (heap-backed) string that double-frees the same ARC storage —
    // undefined behavior that may corrupt the heap or crash non-deterministically rather than throw a
    // catchable exception, which would make for a flaky, process-poisoning test. The over-release is
    // unobservable on a small-form string (both Destroys are no-ops), so a same-process assertion is
    // either UB or vacuous. The durable, deterministic gate against a copy is the structural emitter
    // guard EphemeralSwiftString_ConstructedAtExactlyOneUsingBoundEmitterSite in
    // StringByValueFastPathEmitterTests, which proves the generator never emits a copy of the handle.

    #endregion
}
