// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - `any Encodable` and `any Decodable` read out of Swift and passed back
//
// A Swift-vended `any Encodable` / `any Decodable` has no binding type of its own: Swift picked the
// conformer. The value arrives in C# as the runtime's coding carrier, which owns the existential
// and implements the marker interface, so it can be handed back to any member that takes the same
// existential. Each shape below is one position the carrier has to reach: a plain result, an
// optional result, a protocol requirement's result (witness and proxy sides), and a parameter.

/// A coded class whose instances the allocation tracker counts, so a test can prove the carrier
/// releases the value Swift returned. Only `value` is encoded.
public final class CodingTrackedValue: Codable {
    public var value: Int32
    private let ref: TrackedRef

    private enum CodingKeys: String, CodingKey {
        case value
    }

    public init(value: Int32) {
        self.value = value
        self.ref = TrackedRef(tag: value, category: "CodingTrackedValue")
    }

    public required init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        self.value = try container.decode(Int32.self, forKey: .value)
        self.ref = TrackedRef(tag: value, category: "CodingTrackedValue")
    }

    public func encode(to encoder: Encoder) throws {
        var container = encoder.container(keyedBy: CodingKeys.self)
        try container.encode(value, forKey: .value)
    }
}

private func codingExistentialJSON(_ value: any Encodable) -> String {
    let encoder = JSONEncoder()
    encoder.outputFormatting = [.sortedKeys]
    guard let data = try? encoder.encode(value) else { return "<encode failed>" }
    return String(decoding: data, as: UTF8.self)
}

/// A tracked `any Encodable`.
public func codingMakeTrackedEncodable(_ value: Int32) -> any Encodable {
    CodingTrackedValue(value: value)
}

/// An optional `any Encodable`: nil for a negative value.
public func codingMakeOptionalEncodable(_ value: Int32) -> (any Encodable)? {
    value < 0 ? nil : CodingTrackedValue(value: value)
}

/// What Swift writes for an optional `any Encodable` argument.
public func codingOptionalEncodedJSON(_ value: (any Encodable)?) -> String {
    guard let value else { return "nil" }
    return codingExistentialJSON(value)
}

/// A tracked `any Decodable`.
public func codingMakeDecodable(_ value: Int32) -> any Decodable {
    CodingTrackedValue(value: value)
}

/// An optional `any Decodable`: nil for a negative value.
public func codingMakeOptionalDecodable(_ value: Int32) -> (any Decodable)? {
    value < 0 ? nil : CodingTrackedValue(value: value)
}

/// Decodes `json` as the dynamic type of a Decodable existential, through that type's own
/// `init(from:)`, and reports the decoded `value`.
public func codingDecodeAsDynamicType(_ value: any Decodable, json: String) -> Int32 {
    let type = Swift.type(of: value)
    guard let decoded = try? JSONDecoder().decode(type, from: Data(json.utf8)) else { return -1 }
    return (decoded as? CodingTrackedValue)?.value ?? -2
}

/// A protocol whose requirements return the coding existentials.
public protocol CodingPayloadVending {
    func payload(_ seed: Int32) -> any Encodable
    func optionalPayload(_ seed: Int32) -> (any Encodable)?
}

public final class CodingPayloadVendor: CodingPayloadVending {
    public init() {}
    public func payload(_ seed: Int32) -> any Encodable { CodingTrackedValue(value: seed * 2) }
    public func optionalPayload(_ seed: Int32) -> (any Encodable)? { seed < 0 ? nil : CodingTrackedValue(value: seed * 3) }
}

/// A Swift-vended vendor, read through the protocol's proxy.
public func codingMakePayloadVendor() -> any CodingPayloadVending {
    CodingPayloadVendor()
}

/// What Swift encodes for the vendor's payload, called through the protocol.
public func codingVendedPayloadJSON(_ vendor: any CodingPayloadVending, seed: Int32) -> String {
    codingExistentialJSON(vendor.payload(seed))
}
