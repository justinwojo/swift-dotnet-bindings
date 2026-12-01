// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Subscripts told apart only by argument labels
// Pattern: `subscript(key: String)` beside `subscript(attributes key: String)`. A C# indexer has no
// argument labels, so both project to `this[string]` and the second used to be dropped as a
// duplicate subscript signature. The unlabeled subscript, the one Swift spells `store[key]`, keeps
// the C# indexer; a labeled sibling is reached through methods named from its labels,
// `GetAttributes(key)` and `SetAttributes(key, value)`.

/// A keyed store with a labeled metadata subscript beside its plain one, and a two-index pair.
public final class LabeledSubscriptStore {
    private var values: [String: String] = [:]
    private var attributes: [String: Int] = [:]

    public init() {}

    public subscript(key: String) -> String? {
        get { values[key] }
        set { values[key] = newValue }
    }

    public subscript(attributes key: String) -> Int {
        get { attributes[key] ?? 0 }
        set { attributes[key] = newValue }
    }

    public subscript(row: Int, column: Int) -> Int {
        row + column
    }

    public subscript(row row: Int, column column: Int) -> Int {
        row * 10 + column
    }
}

/// The labeled subscript is declared first: the indexer still goes to the unlabeled one, the
/// subscript Swift reaches with `value[i]`.
public struct LabeledFirstSubscripts {
    public init() {}

    public subscript(scaled value: Int) -> Int {
        value * 100
    }

    public subscript(value: Int) -> Int {
        value
    }
}
