// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - A spelled metatype rules out a concrete-metatype rival
//
// `read<T>(_:atIndex:)` sits beside a concrete `read(_: VendedTimestamp.Type = VendedTimestamp.self,
// atIndex:)`. A specialization leaves the generic overload's `T.Type = T.self` out, so the bare call
// `read(atIndex:)` reaches both, and spelling `Int.self` must rule the concrete overload out: no
// metatype of another struct converts to `VendedTimestamp.Type`. Before the fix the planner could not
// tell, and refused every specialization. The `VendedTimestamp` one stays refused: Swift takes the
// concrete overload for it.

public final class PinnedCellReader {
    private let cells: [any VendedCellConvertible] = [7, 0.5, "pinned", VendedTimestamp(secondsSince1970: 12.5)]

    public init() {}

    /// Decodes the column at `index` as `T`, throwing when it does not hold one.
    public func read<T: VendedCellConvertible>(_ type: T.Type = T.self, atIndex index: Int) throws -> T {
        guard cells.indices.contains(index), let value = T.fromVendedCell(cells[index].vendedCell) else {
            throw PinnedCellReaderError.mismatch(index)
        }
        return value
    }

    /// The concrete overload: a timestamp, shifted by a day so a call that lands here shows it.
    public func read(_ type: VendedTimestamp.Type = VendedTimestamp.self, atIndex index: Int) throws -> VendedTimestamp {
        guard cells.indices.contains(index), let value = VendedTimestamp.fromVendedCell(cells[index].vendedCell) else {
            throw PinnedCellReaderError.mismatch(index)
        }
        return VendedTimestamp(secondsSince1970: value.secondsSince1970 + 86_400)
    }
}

public enum PinnedCellReaderError: Error {
    case mismatch(Int)
}
