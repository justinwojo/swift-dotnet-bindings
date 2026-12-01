// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Hand-rolled partials that give the generated CryptoKit ECDSA signature
// handles (P256, P384 and P521 `Signing.ECDSASignature`) their public surface:
// the raw (r || s) and DER representations, and the initializers that rebuild a
// signature from either. The generator emits the value-witness-backed storage
// and the ISwiftObject plumbing; it cannot name the Swift members, whose
// initializers are generic over DataProtocol and whose representations are Data.
// The representations are byte[], as the generator projects Foundation.Data on
// the curves' key types.
//
// Every call crosses through the SBW_*_ECDSASignature_* @_cdecl shims in
// SBApple.framework (Shims/CryptoKitShims.swift): plain C transitions (bytes as
// a pointer and a count, a representation copied out into a buffer the caller
// frees, the signature through a pointer to its storage), so every runtime
// places them identically.
//
// These are the members the Apple types manifest records for these types
// (`projected_members` in include-types.json and manifest.json), which is what
// lets a CryptoKit binding report them as shipped by the supplement. Add a
// member here and there together.

using System;
using System.Runtime.InteropServices;
using System.Text;
using Swift.Runtime;

namespace Swift.CryptoKit;

/// <summary>The NIST P-256 elliptic curve (CryptoKit <c>P256</c>).</summary>
public readonly partial struct P256
{
    /// <summary>Signing on P-256 (CryptoKit <c>P256.Signing</c>).</summary>
    public readonly partial struct Signing
    {
        /// <summary>
        /// A P-256 ECDSA signature (CryptoKit <c>P256.Signing.ECDSASignature</c>), exchanged as its
        /// raw or DER representation.
        /// </summary>
        public sealed partial class ECDSASignature
        {
            private static TypeMetadata Metadata => _cachedMetadata ??= PInvoke_GetMetadata(TypeMetadataRequest.Complete);

            /// <summary>
            /// Creates a signature from its raw representation, the big-endian scalars r and s
            /// concatenated (<c>init(rawRepresentation:)</c>).
            /// </summary>
            /// <exception cref="SwiftException">The bytes are not a P-256 signature's raw representation.</exception>
            public static unsafe ECDSASignature FromRawRepresentation(ReadOnlySpan<byte> rawRepresentation)
                => new(EcdsaSignatureInterop.Create(Metadata, rawRepresentation, &EcdsaSignatureNative.P256InitRaw));

            /// <summary>
            /// Creates a signature from its DER encoding, an ASN.1 SEQUENCE of the INTEGERs r and s
            /// (<c>init(derRepresentation:)</c>).
            /// </summary>
            /// <exception cref="SwiftException">The bytes are not a DER-encoded P-256 signature.</exception>
            public static unsafe ECDSASignature FromDerRepresentation(ReadOnlySpan<byte> derRepresentation)
                => new(EcdsaSignatureInterop.Create(Metadata, derRepresentation, &EcdsaSignatureNative.P256InitDer));

            /// <summary>
            /// The raw representation: the big-endian scalars r and s concatenated
            /// (<c>rawRepresentation</c>). Setting it replaces the signature's bytes unchecked, as
            /// the Swift property does.
            /// </summary>
            public unsafe byte[] RawRepresentation
            {
                get
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    return EcdsaSignatureInterop.Read(_payload, &EcdsaSignatureNative.P256GetRaw);
                }
                set
                {
                    ArgumentNullException.ThrowIfNull(value);
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    EcdsaSignatureInterop.Write(_payload, value, &EcdsaSignatureNative.P256SetRaw);
                }
            }

            /// <summary>The DER encoding of the signature (<c>derRepresentation</c>).</summary>
            public unsafe byte[] DerRepresentation
            {
                get
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    return EcdsaSignatureInterop.Read(_payload, &EcdsaSignatureNative.P256GetDer);
                }
            }
        }
    }
}

/// <summary>The NIST P-384 elliptic curve (CryptoKit <c>P384</c>).</summary>
public readonly partial struct P384
{
    /// <summary>Signing on P-384 (CryptoKit <c>P384.Signing</c>).</summary>
    public readonly partial struct Signing
    {
        /// <summary>
        /// A P-384 ECDSA signature (CryptoKit <c>P384.Signing.ECDSASignature</c>), exchanged as its
        /// raw or DER representation.
        /// </summary>
        public sealed partial class ECDSASignature
        {
            private static TypeMetadata Metadata => _cachedMetadata ??= PInvoke_GetMetadata(TypeMetadataRequest.Complete);

            /// <summary>
            /// Creates a signature from its raw representation, the big-endian scalars r and s
            /// concatenated (<c>init(rawRepresentation:)</c>).
            /// </summary>
            /// <exception cref="SwiftException">The bytes are not a P-384 signature's raw representation.</exception>
            public static unsafe ECDSASignature FromRawRepresentation(ReadOnlySpan<byte> rawRepresentation)
                => new(EcdsaSignatureInterop.Create(Metadata, rawRepresentation, &EcdsaSignatureNative.P384InitRaw));

            /// <summary>
            /// Creates a signature from its DER encoding, an ASN.1 SEQUENCE of the INTEGERs r and s
            /// (<c>init(derRepresentation:)</c>).
            /// </summary>
            /// <exception cref="SwiftException">The bytes are not a DER-encoded P-384 signature.</exception>
            public static unsafe ECDSASignature FromDerRepresentation(ReadOnlySpan<byte> derRepresentation)
                => new(EcdsaSignatureInterop.Create(Metadata, derRepresentation, &EcdsaSignatureNative.P384InitDer));

            /// <summary>
            /// The raw representation: the big-endian scalars r and s concatenated
            /// (<c>rawRepresentation</c>). Setting it replaces the signature's bytes unchecked, as
            /// the Swift property does.
            /// </summary>
            public unsafe byte[] RawRepresentation
            {
                get
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    return EcdsaSignatureInterop.Read(_payload, &EcdsaSignatureNative.P384GetRaw);
                }
                set
                {
                    ArgumentNullException.ThrowIfNull(value);
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    EcdsaSignatureInterop.Write(_payload, value, &EcdsaSignatureNative.P384SetRaw);
                }
            }

            /// <summary>The DER encoding of the signature (<c>derRepresentation</c>).</summary>
            public unsafe byte[] DerRepresentation
            {
                get
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    return EcdsaSignatureInterop.Read(_payload, &EcdsaSignatureNative.P384GetDer);
                }
            }
        }
    }
}

/// <summary>The NIST P-521 elliptic curve (CryptoKit <c>P521</c>).</summary>
public readonly partial struct P521
{
    /// <summary>Signing on P-521 (CryptoKit <c>P521.Signing</c>).</summary>
    public readonly partial struct Signing
    {
        /// <summary>
        /// A P-521 ECDSA signature (CryptoKit <c>P521.Signing.ECDSASignature</c>), exchanged as its
        /// raw or DER representation.
        /// </summary>
        public sealed partial class ECDSASignature
        {
            private static TypeMetadata Metadata => _cachedMetadata ??= PInvoke_GetMetadata(TypeMetadataRequest.Complete);

            /// <summary>
            /// Creates a signature from its raw representation, the big-endian scalars r and s
            /// concatenated (<c>init(rawRepresentation:)</c>).
            /// </summary>
            /// <exception cref="SwiftException">The bytes are not a P-521 signature's raw representation.</exception>
            public static unsafe ECDSASignature FromRawRepresentation(ReadOnlySpan<byte> rawRepresentation)
                => new(EcdsaSignatureInterop.Create(Metadata, rawRepresentation, &EcdsaSignatureNative.P521InitRaw));

            /// <summary>
            /// Creates a signature from its DER encoding, an ASN.1 SEQUENCE of the INTEGERs r and s
            /// (<c>init(derRepresentation:)</c>).
            /// </summary>
            /// <exception cref="SwiftException">The bytes are not a DER-encoded P-521 signature.</exception>
            public static unsafe ECDSASignature FromDerRepresentation(ReadOnlySpan<byte> derRepresentation)
                => new(EcdsaSignatureInterop.Create(Metadata, derRepresentation, &EcdsaSignatureNative.P521InitDer));

            /// <summary>
            /// The raw representation: the big-endian scalars r and s concatenated
            /// (<c>rawRepresentation</c>). Setting it replaces the signature's bytes unchecked, as
            /// the Swift property does.
            /// </summary>
            public unsafe byte[] RawRepresentation
            {
                get
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    return EcdsaSignatureInterop.Read(_payload, &EcdsaSignatureNative.P521GetRaw);
                }
                set
                {
                    ArgumentNullException.ThrowIfNull(value);
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    EcdsaSignatureInterop.Write(_payload, value, &EcdsaSignatureNative.P521SetRaw);
                }
            }

            /// <summary>The DER encoding of the signature (<c>derRepresentation</c>).</summary>
            public unsafe byte[] DerRepresentation
            {
                get
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    return EcdsaSignatureInterop.Read(_payload, &EcdsaSignatureNative.P521GetDer);
                }
            }
        }
    }
}

/// <summary>The curve-independent halves of the ECDSA signature members.</summary>
internal static class EcdsaSignatureInterop
{
    /// <summary>
    /// Allocates storage for one signature and runs <paramref name="init"/> into it. Returns the
    /// initialized storage, or frees it and throws the Swift error's description.
    /// </summary>
    public static unsafe IntPtr Create(
        TypeMetadata metadata,
        ReadOnlySpan<byte> bytes,
        delegate*<byte*, nint, void*, byte**, nint*, nint> init)
    {
        var storage = NativeMemory.Alloc((nuint)metadata.Size);
        byte* error = null;
        nint errorLength = 0;
        nint status;
        try
        {
            fixed (byte* pointer = bytes)
            {
                status = init(pointer, bytes.Length, storage, &error, &errorLength);
            }
        }
        catch
        {
            NativeMemory.Free(storage);
            throw;
        }
        if (status == 0)
            return (IntPtr)storage;

        // The shim initializes nothing when Swift throws.
        NativeMemory.Free(storage);
        string message;
        try
        {
            message = error == null || errorLength <= 0
                ? "CryptoKit rejected the signature bytes."
                : Encoding.UTF8.GetString(error, (int)errorLength);
        }
        finally
        {
            if (error != null) EcdsaSignatureNative.FreeBuffer(error);
        }
        throw new SwiftException(message);
    }

    /// <summary>
    /// Reads one bytes-valued member of the signature behind <paramref name="payload"/>: the shim
    /// copies the bytes into a buffer this frees.
    /// </summary>
    public static unsafe byte[] Read<T>(SwiftSafeHandle<T> payload, delegate*<void*, byte**, nint*, void> get)
        where T : ISwiftObject
    {
        bool addedRef = false;
        payload.DangerousAddRef(ref addedRef);
        byte* bytes = null;
        nint count = 0;
        try
        {
            get((void*)payload.DangerousGetHandle(), &bytes, &count);
            return new ReadOnlySpan<byte>(bytes, checked((int)count)).ToArray();
        }
        finally
        {
            // Release first, and free only a buffer the shim wrote: if the shim never ran (its import
            // failed), a second call into the library would mask that exception.
            if (addedRef) payload.DangerousRelease();
            if (bytes != null) EcdsaSignatureNative.FreeBuffer(bytes);
        }
    }

    /// <summary>Assigns a bytes-valued member of the signature behind <paramref name="payload"/>.</summary>
    public static unsafe void Write<T>(SwiftSafeHandle<T> payload, ReadOnlySpan<byte> bytes, delegate*<void*, byte*, nint, void> set)
        where T : ISwiftObject
    {
        bool addedRef = false;
        payload.DangerousAddRef(ref addedRef);
        try
        {
            fixed (byte* pointer = bytes)
            {
                set((void*)payload.DangerousGetHandle(), pointer, bytes.Length);
            }
        }
        finally
        {
            if (addedRef) payload.DangerousRelease();
        }
    }
}

/// <summary>
/// The SBApple shims behind the ECDSA signature partials. C convention (the platform default, so
/// no [UnmanagedCallConv]): none of these is a Swift-convention transition.
/// </summary>
internal static partial class EcdsaSignatureNative
{
    private const string Library = "SBApple";

    [LibraryImport(Library, EntryPoint = "SBW_ECDSASignature_FreeBuffer")]
    public static unsafe partial void FreeBuffer(byte* buffer);

    [LibraryImport(Library, EntryPoint = "SBW_P256_ECDSASignature_InitRaw")]
    public static unsafe partial nint P256InitRaw(byte* bytes, nint count, void* result, byte** errorUtf8, nint* errorLength);

    [LibraryImport(Library, EntryPoint = "SBW_P256_ECDSASignature_InitDer")]
    public static unsafe partial nint P256InitDer(byte* bytes, nint count, void* result, byte** errorUtf8, nint* errorLength);

    [LibraryImport(Library, EntryPoint = "SBW_P256_ECDSASignature_GetRaw")]
    public static unsafe partial void P256GetRaw(void* signature, byte** bytes, nint* count);

    [LibraryImport(Library, EntryPoint = "SBW_P256_ECDSASignature_SetRaw")]
    public static unsafe partial void P256SetRaw(void* signature, byte* bytes, nint count);

    [LibraryImport(Library, EntryPoint = "SBW_P256_ECDSASignature_GetDer")]
    public static unsafe partial void P256GetDer(void* signature, byte** bytes, nint* count);

    [LibraryImport(Library, EntryPoint = "SBW_P384_ECDSASignature_InitRaw")]
    public static unsafe partial nint P384InitRaw(byte* bytes, nint count, void* result, byte** errorUtf8, nint* errorLength);

    [LibraryImport(Library, EntryPoint = "SBW_P384_ECDSASignature_InitDer")]
    public static unsafe partial nint P384InitDer(byte* bytes, nint count, void* result, byte** errorUtf8, nint* errorLength);

    [LibraryImport(Library, EntryPoint = "SBW_P384_ECDSASignature_GetRaw")]
    public static unsafe partial void P384GetRaw(void* signature, byte** bytes, nint* count);

    [LibraryImport(Library, EntryPoint = "SBW_P384_ECDSASignature_SetRaw")]
    public static unsafe partial void P384SetRaw(void* signature, byte* bytes, nint count);

    [LibraryImport(Library, EntryPoint = "SBW_P384_ECDSASignature_GetDer")]
    public static unsafe partial void P384GetDer(void* signature, byte** bytes, nint* count);

    [LibraryImport(Library, EntryPoint = "SBW_P521_ECDSASignature_InitRaw")]
    public static unsafe partial nint P521InitRaw(byte* bytes, nint count, void* result, byte** errorUtf8, nint* errorLength);

    [LibraryImport(Library, EntryPoint = "SBW_P521_ECDSASignature_InitDer")]
    public static unsafe partial nint P521InitDer(byte* bytes, nint count, void* result, byte** errorUtf8, nint* errorLength);

    [LibraryImport(Library, EntryPoint = "SBW_P521_ECDSASignature_GetRaw")]
    public static unsafe partial void P521GetRaw(void* signature, byte** bytes, nint* count);

    [LibraryImport(Library, EntryPoint = "SBW_P521_ECDSASignature_SetRaw")]
    public static unsafe partial void P521SetRaw(void* signature, byte* bytes, nint count);

    [LibraryImport(Library, EntryPoint = "SBW_P521_ECDSASignature_GetDer")]
    public static unsafe partial void P521GetDer(void* signature, byte** bytes, nint* count);
}
