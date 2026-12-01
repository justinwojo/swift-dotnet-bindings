// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// @_cdecl access to the CryptoKit ECDSA signature value types the supplement
// owns (P256, P384 and P521 `Signing.ECDSASignature`). The supplement emits
// each of them as a value-witness-backed handle; these shims give the handle
// its byte representations and the initializers that rebuild a signature
// from bytes, so a signature can leave the process (a JWT ES256 token, a
// WebAuthn assertion) and come back.
//
// The Swift initializers are generic over `DataProtocol` and the
// representations are `Data`, neither of which a managed caller can name.
// Through these shims every transition is plain C: bytes in as a pointer and
// a count, a representation out as a copy of its bytes in a buffer the shim
// allocates, a signature in and out through a pointer to its value-witness
// storage. A thrown error comes back as its description, a UTF-8 buffer.
// The caller frees every buffer with `SBW_ECDSASignature_FreeBuffer`, so no
// Swift value outlives the call that produced it.

import CryptoKit
import Foundation

private func sbwBytes(_ bytes: UnsafeRawPointer?, _ count: Int) -> Data {
    bytes.map { Data(bytes: $0, count: count) } ?? Data()
}

/// Builds a signature with `make` into `result` (uninitialized storage of the
/// signature's size and alignment). Returns 0 and initializes `result`, or
/// returns 1, leaves `result` uninitialized and writes the error's description.
private func sbwInitSignature<Signature>(
    _ make: (Data) throws -> Signature,
    _ bytes: UnsafeRawPointer?,
    _ count: Int,
    _ result: UnsafeMutableRawPointer,
    _ errorUtf8: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>,
    _ errorLength: UnsafeMutablePointer<Int>
) -> Int {
    errorUtf8.pointee = nil
    errorLength.pointee = 0
    do {
        let signature = try make(sbwBytes(bytes, count))
        result.assumingMemoryBound(to: Signature.self).initialize(to: signature)
        return 0
    } catch {
        let text = String(describing: error)
        let utf8 = Array(text.utf8)
        let buffer = UnsafeMutablePointer<UInt8>.allocate(capacity: max(utf8.count, 1))
        buffer.initialize(from: utf8, count: utf8.count)
        errorUtf8.pointee = buffer
        errorLength.pointee = utf8.count
        return 1
    }
}

/// Copies `value` into a new buffer the caller frees with `SBW_ECDSASignature_FreeBuffer`.
private func sbwCopyOut(
    _ value: Data,
    _ bytes: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>,
    _ count: UnsafeMutablePointer<Int>
) {
    let buffer = UnsafeMutablePointer<UInt8>.allocate(capacity: max(value.count, 1))
    value.copyBytes(to: buffer, count: value.count)
    bytes.pointee = buffer
    count.pointee = value.count
}

/// Frees a buffer written by one of these shims (an error description or a
/// representation's bytes). Safe with nil.
@_cdecl("SBW_ECDSASignature_FreeBuffer")
public func sbw_ecdsaSignatureFreeBuffer(_ buffer: UnsafeMutablePointer<UInt8>?) {
    buffer?.deallocate()
}

// MARK: - P256.Signing.ECDSASignature

@_cdecl("SBW_P256_ECDSASignature_InitRaw")
public func sbw_p256EcdsaSignatureInitRaw(
    _ bytes: UnsafeRawPointer?, _ count: Int, _ result: UnsafeMutableRawPointer,
    _ errorUtf8: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>, _ errorLength: UnsafeMutablePointer<Int>
) -> Int {
    sbwInitSignature({ try P256.Signing.ECDSASignature(rawRepresentation: $0) }, bytes, count, result, errorUtf8, errorLength)
}

@_cdecl("SBW_P256_ECDSASignature_InitDer")
public func sbw_p256EcdsaSignatureInitDer(
    _ bytes: UnsafeRawPointer?, _ count: Int, _ result: UnsafeMutableRawPointer,
    _ errorUtf8: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>, _ errorLength: UnsafeMutablePointer<Int>
) -> Int {
    sbwInitSignature({ try P256.Signing.ECDSASignature(derRepresentation: $0) }, bytes, count, result, errorUtf8, errorLength)
}

@_cdecl("SBW_P256_ECDSASignature_GetRaw")
public func sbw_p256EcdsaSignatureGetRaw(
    _ signature: UnsafeRawPointer,
    _ bytes: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>, _ count: UnsafeMutablePointer<Int>
) {
    sbwCopyOut(signature.assumingMemoryBound(to: P256.Signing.ECDSASignature.self).pointee.rawRepresentation, bytes, count)
}

@_cdecl("SBW_P256_ECDSASignature_SetRaw")
public func sbw_p256EcdsaSignatureSetRaw(_ signature: UnsafeMutableRawPointer, _ bytes: UnsafeRawPointer?, _ count: Int) {
    signature.assumingMemoryBound(to: P256.Signing.ECDSASignature.self).pointee.rawRepresentation = sbwBytes(bytes, count)
}

@_cdecl("SBW_P256_ECDSASignature_GetDer")
public func sbw_p256EcdsaSignatureGetDer(
    _ signature: UnsafeRawPointer,
    _ bytes: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>, _ count: UnsafeMutablePointer<Int>
) {
    sbwCopyOut(signature.assumingMemoryBound(to: P256.Signing.ECDSASignature.self).pointee.derRepresentation, bytes, count)
}

// MARK: - P384.Signing.ECDSASignature

@_cdecl("SBW_P384_ECDSASignature_InitRaw")
public func sbw_p384EcdsaSignatureInitRaw(
    _ bytes: UnsafeRawPointer?, _ count: Int, _ result: UnsafeMutableRawPointer,
    _ errorUtf8: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>, _ errorLength: UnsafeMutablePointer<Int>
) -> Int {
    sbwInitSignature({ try P384.Signing.ECDSASignature(rawRepresentation: $0) }, bytes, count, result, errorUtf8, errorLength)
}

@_cdecl("SBW_P384_ECDSASignature_InitDer")
public func sbw_p384EcdsaSignatureInitDer(
    _ bytes: UnsafeRawPointer?, _ count: Int, _ result: UnsafeMutableRawPointer,
    _ errorUtf8: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>, _ errorLength: UnsafeMutablePointer<Int>
) -> Int {
    sbwInitSignature({ try P384.Signing.ECDSASignature(derRepresentation: $0) }, bytes, count, result, errorUtf8, errorLength)
}

@_cdecl("SBW_P384_ECDSASignature_GetRaw")
public func sbw_p384EcdsaSignatureGetRaw(
    _ signature: UnsafeRawPointer,
    _ bytes: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>, _ count: UnsafeMutablePointer<Int>
) {
    sbwCopyOut(signature.assumingMemoryBound(to: P384.Signing.ECDSASignature.self).pointee.rawRepresentation, bytes, count)
}

@_cdecl("SBW_P384_ECDSASignature_SetRaw")
public func sbw_p384EcdsaSignatureSetRaw(_ signature: UnsafeMutableRawPointer, _ bytes: UnsafeRawPointer?, _ count: Int) {
    signature.assumingMemoryBound(to: P384.Signing.ECDSASignature.self).pointee.rawRepresentation = sbwBytes(bytes, count)
}

@_cdecl("SBW_P384_ECDSASignature_GetDer")
public func sbw_p384EcdsaSignatureGetDer(
    _ signature: UnsafeRawPointer,
    _ bytes: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>, _ count: UnsafeMutablePointer<Int>
) {
    sbwCopyOut(signature.assumingMemoryBound(to: P384.Signing.ECDSASignature.self).pointee.derRepresentation, bytes, count)
}

// MARK: - P521.Signing.ECDSASignature

@_cdecl("SBW_P521_ECDSASignature_InitRaw")
public func sbw_p521EcdsaSignatureInitRaw(
    _ bytes: UnsafeRawPointer?, _ count: Int, _ result: UnsafeMutableRawPointer,
    _ errorUtf8: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>, _ errorLength: UnsafeMutablePointer<Int>
) -> Int {
    sbwInitSignature({ try P521.Signing.ECDSASignature(rawRepresentation: $0) }, bytes, count, result, errorUtf8, errorLength)
}

@_cdecl("SBW_P521_ECDSASignature_InitDer")
public func sbw_p521EcdsaSignatureInitDer(
    _ bytes: UnsafeRawPointer?, _ count: Int, _ result: UnsafeMutableRawPointer,
    _ errorUtf8: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>, _ errorLength: UnsafeMutablePointer<Int>
) -> Int {
    sbwInitSignature({ try P521.Signing.ECDSASignature(derRepresentation: $0) }, bytes, count, result, errorUtf8, errorLength)
}

@_cdecl("SBW_P521_ECDSASignature_GetRaw")
public func sbw_p521EcdsaSignatureGetRaw(
    _ signature: UnsafeRawPointer,
    _ bytes: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>, _ count: UnsafeMutablePointer<Int>
) {
    sbwCopyOut(signature.assumingMemoryBound(to: P521.Signing.ECDSASignature.self).pointee.rawRepresentation, bytes, count)
}

@_cdecl("SBW_P521_ECDSASignature_SetRaw")
public func sbw_p521EcdsaSignatureSetRaw(_ signature: UnsafeMutableRawPointer, _ bytes: UnsafeRawPointer?, _ count: Int) {
    signature.assumingMemoryBound(to: P521.Signing.ECDSASignature.self).pointee.rawRepresentation = sbwBytes(bytes, count)
}

@_cdecl("SBW_P521_ECDSASignature_GetDer")
public func sbw_p521EcdsaSignatureGetDer(
    _ signature: UnsafeRawPointer,
    _ bytes: UnsafeMutablePointer<UnsafeMutablePointer<UInt8>?>, _ count: UnsafeMutablePointer<Int>
) {
    sbwCopyOut(signature.assumingMemoryBound(to: P521.Signing.ECDSASignature.self).pointee.derRepresentation, bytes, count)
}
