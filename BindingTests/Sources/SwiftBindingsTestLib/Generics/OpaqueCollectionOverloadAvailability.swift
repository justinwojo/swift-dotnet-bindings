// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Availability of overloads taking `some Collection<some P>`

/// An element protocol the overloads below take collections of.
public protocol OpaqueElement {}
extension String: OpaqueElement {}

/// Two overloads of one name, above the deployment target, whose parameters are opaque collections.
/// The interface keys each overload's availability by its parameter types, and `some Collection<some
/// P>` cannot be spelled back from the ABI, so the first overload found no availability record and
/// its concrete specializations were called with no `@available`, failing the wrapper compile. The
/// floor now comes from the ABI descriptor itself.
public final class OpaqueOverloadStore {
    @available(iOS 16.0, macOS 13.0, tvOS 16.0, *)
    public static func list(_ values: some Collection<some OpaqueElement>) -> String {
        "some:\(values.count)"
    }

    @available(iOS 16.0, macOS 13.0, tvOS 16.0, *)
    public static func list(_ values: some Collection<any OpaqueElement>) -> String {
        "any:\(values.count)"
    }
}
