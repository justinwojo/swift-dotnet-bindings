// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Reading Swift-vended `any P` values of a protocol C# cannot implement
//
// The shape of a database row. A row hands out its column values as `(any VendedCellConvertible)?`,
// and `VendedCellConvertible` carries a static requirement (`fromVendedCell(_:)`, the decoding
// entry point), so C# cannot implement it: no reverse-dispatch carrier can witness a static method.
// Reading a value Swift hands out never needs that carrier, though — the value already carries its
// own witness table. Before the fix the protocol's proxy class was suppressed together with the
// carrier, and both subscripts became `NotSupportedException` stubs marked SB0006.
//
// The row also decodes a column into a concrete type through two same-named generic overloads,
// the general `decode<T: VendedCellConvertible>(_:atIndex:)` and a fast path constrained to
// `VendedCellConvertible & VendedFastDecodable`. Both take the type as a defaulted `T.Type = T.self`
// argument. A specialized binding leaves that argument out, so Swift ranks both overloads for the
// call and every specialization was refused as ambiguous, even for conformers the fast path can
// never apply to (Int, Double, String, VendedTimestamp). `VendedFlag` conforms to both protocols,
// so for it the general overload genuinely loses to the fast path and its specialization stays
// refused; the fast path's own `VendedFlag` specialization binds. With the metatype left out the
// specializations differ only in their result, so each is named by its conformer.

/// A column value, the way a database hands it out: null, an integer, a real or a text.
public struct VendedCell {
    enum Storage {
        case null
        case integer(Int)
        case real(Double)
        case text(String)
    }

    let storage: Storage

    init(_ storage: Storage) { self.storage = storage }

    /// True for a NULL column.
    public var isNull: Bool {
        if case .null = storage { return true }
        return false
    }

    /// The integer the column holds, or nil.
    public var integerValue: Int? {
        if case .integer(let value) = storage { return value }
        return nil
    }

    /// The real the column holds, or nil.
    public var realValue: Double? {
        if case .real(let value) = storage { return value }
        return nil
    }

    /// The text the column holds, or nil.
    public var textValue: String? {
        if case .text(let value) = storage { return value }
        return nil
    }
}

/// A value a column can hold. The static requirement makes it impossible for C# to implement.
public protocol VendedCellConvertible {
    /// The column value this value is stored as.
    var vendedCell: VendedCell { get }
    /// A short description of the stored kind, read through the witness table.
    var vendedKind: String { get }
    /// Decodes a value from a column value.
    static func fromVendedCell(_ cell: VendedCell) -> Self?
}

/// The rival overload's extra constraint: a decoding fast path only some types opt into.
public protocol VendedFastDecodable {
    static func fastDecode(_ cell: VendedCell) -> Self
}

extension Int: VendedCellConvertible {
    public var vendedCell: VendedCell { VendedCell(.integer(self)) }
    public var vendedKind: String { "integer" }
    public static func fromVendedCell(_ cell: VendedCell) -> Int? { cell.integerValue }
}

extension Double: VendedCellConvertible {
    public var vendedCell: VendedCell { VendedCell(.real(self)) }
    public var vendedKind: String { "real" }
    public static func fromVendedCell(_ cell: VendedCell) -> Double? {
        cell.realValue ?? cell.integerValue.map(Double.init)
    }
}

extension String: VendedCellConvertible {
    public var vendedCell: VendedCell { VendedCell(.text(self)) }
    public var vendedKind: String { "text" }
    public static func fromVendedCell(_ cell: VendedCell) -> String? { cell.textValue }
}

/// A date-like value stored as seconds since 1970 in a real column.
public struct VendedTimestamp: VendedCellConvertible {
    public var secondsSince1970: Double
    public init(secondsSince1970: Double) { self.secondsSince1970 = secondsSince1970 }
    public var vendedCell: VendedCell { VendedCell(.real(secondsSince1970)) }
    public var vendedKind: String { "timestamp" }
    public static func fromVendedCell(_ cell: VendedCell) -> VendedTimestamp? {
        cell.realValue.map { VendedTimestamp(secondsSince1970: $0) }
    }
}

/// A flag stored as 0/1 in an integer column. It opts into the fast path, so for it the fast
/// overload of `decode` is the one Swift calls.
public struct VendedFlag: VendedCellConvertible, VendedFastDecodable {
    public var isOn: Bool
    public init(isOn: Bool) { self.isOn = isOn }
    public var vendedCell: VendedCell { VendedCell(.integer(isOn ? 1 : 0)) }
    public var vendedKind: String { "flag" }
    public static func fromVendedCell(_ cell: VendedCell) -> VendedFlag? {
        cell.integerValue.map { VendedFlag(isOn: $0 != 0) }
    }
    public static func fastDecode(_ cell: VendedCell) -> VendedFlag {
        VendedFlag(isOn: (cell.integerValue ?? 0) != 0)
    }
}

/// A failed decode.
public enum VendedRowError: Error {
    case columnOutOfRange
    case typeMismatch
}

/// A fixed row: id 42, ratio 2.5, name "vended", created 1_700_000_000.5, enabled true, and a NULL
/// `note` column.
public final class VendedRow {
    private let names = ["id", "ratio", "name", "created", "enabled", "note"]
    private let cells: [(any VendedCellConvertible)?] = [
        42,
        2.5,
        "vended",
        VendedTimestamp(secondsSince1970: 1_700_000_000.5),
        VendedFlag(isOn: true),
        nil,
    ]

    public init() {}

    /// The number of columns.
    public var columnCount: Int { cells.count }

    /// The value at a column index, nil for NULL or an index out of range.
    public subscript(_ index: Int) -> (any VendedCellConvertible)? {
        cells.indices.contains(index) ? cells[index] : nil
    }

    /// The value of a named column, nil for NULL or an unknown name.
    public subscript(_ columnName: String) -> (any VendedCellConvertible)? {
        names.firstIndex(of: columnName).flatMap { cells[$0] }
    }

    /// Every non-NULL value, in column order.
    public func values() -> [any VendedCellConvertible] {
        cells.compactMap { $0 }
    }

    /// Decodes the column at `index` as `T` through `T.fromVendedCell(_:)`.
    public func decode<T: VendedCellConvertible>(_ type: T.Type = T.self, atIndex index: Int) throws -> T {
        guard cells.indices.contains(index), let cell = cells[index]?.vendedCell else {
            throw VendedRowError.columnOutOfRange
        }
        guard let value = T.fromVendedCell(cell) else { throw VendedRowError.typeMismatch }
        return value
    }

    /// Decodes the column at `index` as `T` through the fast path. Swift picks this overload over
    /// the general one for every type that conforms to both protocols.
    public func decode<T: VendedCellConvertible & VendedFastDecodable>(_ type: T.Type = T.self, atIndex index: Int) throws -> T {
        guard cells.indices.contains(index), let cell = cells[index]?.vendedCell else {
            throw VendedRowError.columnOutOfRange
        }
        return T.fastDecode(cell)
    }
}
