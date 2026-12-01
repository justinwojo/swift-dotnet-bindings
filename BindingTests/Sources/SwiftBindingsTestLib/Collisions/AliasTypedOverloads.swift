// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Overloads that share their labels, one spelled through a typealias
// Pattern: two overloads with the same labels whose differing parameter is written through a
// typealias in one of them. The interface keeps the alias spelling while the ABI descriptor prints
// the type it names, so the per-overload interface facts (parameter names, default values) were
// keyed by a signature the ABI never produced. The aliased overload then fell back onto the
// label-only entry, which carries the last declaration's values: it took the sibling's parameter
// name and default.

/// The value the aliased overload takes.
@frozen
public struct AliasOverloadPayload {
    public let weight: Int32

    public init(weight: Int32) {
        self.weight = weight
    }
}

/// A module-level alias of a standard-library type.
public typealias AliasOverloadCount = Int32

/// Two `describe(_:prefix:)` overloads that share their labels.
public enum AliasOverloadDescriber {
    /// A member alias of a module type.
    public typealias Item = AliasOverloadPayload

    public static func describe(_ item: AliasOverloadDescriber.Item, prefix: String = "item") -> String {
        "\(prefix):\(item.weight)"
    }

    public static func describe(_ count: AliasOverloadCount, prefix: String = "count") -> String {
        "\(prefix)#\(count)"
    }
}
