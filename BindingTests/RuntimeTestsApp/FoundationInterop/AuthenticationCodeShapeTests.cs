// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Reflection;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.FoundationInterop;

/// <summary>
/// A message authentication code and its authenticator, in the shape a crypto framework uses: the
/// code is generic over its hash function and gets equality from a protocol that refines
/// <c>Hashable</c> and <c>ContiguousBytes</c>, with <c>==</c> supplied by that protocol's extension.
/// Two codes compare through Swift's own <c>==</c>; their bytes come out through <c>ToArray()</c>;
/// and the authenticator's any-bytes overload checks them. The overload taking the code type itself
/// has no ABI-correct call path for an open hash function, so it stays refused with its marker and
/// the bytes overload is the way to check a code.
/// </summary>
public class AuthenticationCodeShapeTests : TestBase
{
    public AuthenticationCodeShapeTests(TestResults results) : base(results) { }

    public void TestCodesCompareThroughSwiftsEquality()
    {
        using var first = CodeSealerSwiftBindingsTestLib_XorByteHasherCsmExtensions.Code(new byte[] { 1, 2, 3 });
        using var second = CodeSealerSwiftBindingsTestLib_XorByteHasherCsmExtensions.Code(new byte[] { 1, 2, 3 });
        using var other = CodeSealerSwiftBindingsTestLib_XorByteHasherCsmExtensions.Code(new byte[] { 1, 2, 4 });

        AssertFalse(ReferenceEquals(first, second), "two codes made separately are two objects");
        AssertTrue(first.Equals(second), "codes of the same data are equal");
        AssertTrue(first == second, "== agrees with Equals");
        AssertFalse(first.Equals(other), "codes of different data are not equal");
        AssertTrue(first != other, "!= agrees with Equals");
        AssertEqual(first.GetHashCode(), second.GetHashCode(), "equal codes hash alike");
        AssertEqual(1, new HashSet<SealedCode<XorByteHasher>> { first, second }.Count, "a set merges equal codes");
    }

    public void TestCodeBytesComeOutAndCompare()
    {
        using var code = CodeSealerSwiftBindingsTestLib_XorByteHasherCsmExtensions.Code(new byte[] { 1, 2, 3 });
        using var again = CodeSealerSwiftBindingsTestLib_XorByteHasherCsmExtensions.Code(new byte[] { 1, 2, 3 });

        AssertEqual("5B-58-59-5A", System.BitConverter.ToString(code.ToArray()), "the code's bytes");
        AssertEqual(code.ByteCount, code.ToArray().Length, "ToArray copies byteCount bytes");
        AssertTrue(code.ToArray().AsSpan().SequenceEqual(again.ToArray()), "equal codes have equal bytes");
    }

    public void TestBytesOverloadChecksACode()
    {
        using var code = CodeSealerSwiftBindingsTestLib_XorByteHasherCsmExtensions.Code(new byte[] { 7, 8 });
        var bytes = code.ToArray();

        AssertTrue(CodeSealerSwiftBindingsTestLib_XorByteHasherCsmExtensions.IsValidCode(bytes, new byte[] { 7, 8 }),
            "a code's bytes check against its data");
        AssertFalse(CodeSealerSwiftBindingsTestLib_XorByteHasherCsmExtensions.IsValidCode(bytes, new byte[] { 7, 9 }),
            "and not against other data");
        bytes[0] ^= 0xFF;
        AssertFalse(CodeSealerSwiftBindingsTestLib_XorByteHasherCsmExtensions.IsValidCode(bytes, new byte[] { 7, 8 }),
            "a tampered code fails");
    }

    [System.Diagnostics.CodeAnalysis.DynamicDependency(
        System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods, typeof(CodeSealer<XorByteHasher>))]
    public void TestCodeTypedOverloadStaysRefusedWithItsMarker()
    {
        var codeTyped = typeof(CodeSealer<XorByteHasher>)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == "IsValidCode" && m.GetParameters()[0].ParameterType == typeof(SealedCode<XorByteHasher>));
        var marker = codeTyped.GetCustomAttribute<ObsoleteAttribute>();
        AssertTrue(marker is { DiagnosticId: "SB0009" }, "the refused overload carries its SB0009 marker");

        using var code = CodeSealerSwiftBindingsTestLib_XorByteHasherCsmExtensions.Code(new byte[] { 7, 8 });
#pragma warning disable SB0009 // the refusal is what this test checks
        AssertThrows<NotSupportedException>(() => CodeSealer<XorByteHasher>.IsValidCode(code, code),
            "calling it refuses instead of reaching Swift");
#pragma warning restore SB0009
    }
}
