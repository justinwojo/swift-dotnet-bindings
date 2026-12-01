// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// A @frozen struct whose only stored property is a Data, the shape of a sealed box holding its
// combined bytes. Its Data payload is past the inline threshold and lives in a separate
// allocation whose deallocator records into the lifetime counters, so a managed probe can tell
// whether the struct's +1 on that storage is ever released once the managed copy is disposed.

private let envelopePayloadByteCount = 4096

private func makeTrackedEnvelopePayload(tag: Int32) -> Data {
    let bytes = UnsafeMutableRawPointer.allocate(byteCount: envelopePayloadByteCount, alignment: 1)
    bytes.initializeMemory(as: UInt8.self, repeating: UInt8(truncatingIfNeeded: tag), count: envelopePayloadByteCount)
    let serial = recordTrackedAllocation(category: "EnvelopeDataStorage", tag: tag)
    return Data(
        bytesNoCopy: bytes,
        count: envelopePayloadByteCount,
        deallocator: .custom { pointer, _ in
            pointer.deallocate()
            recordTrackedDeallocation(serial: serial)
        })
}

@frozen public struct TrackedDataEnvelope {
    public let payload: Data

    public init(payload: Data) {
        self.payload = payload
    }

    /// A new envelope over a fresh tracked payload filled with `tag`.
    public static func make(tag: Int32) -> TrackedDataEnvelope {
        TrackedDataEnvelope(payload: makeTrackedEnvelopePayload(tag: tag))
    }

    public var length: Int { payload.count }

    public var firstByte: UInt8 { payload.first ?? 0 }
}

/// Holds an envelope and hands it out by value through a property, the accessor shape.
public final class TrackedDataEnvelopeHolder {
    public let envelope: TrackedDataEnvelope

    public init(tag: Int32) {
        envelope = TrackedDataEnvelope.make(tag: tag)
    }
}
