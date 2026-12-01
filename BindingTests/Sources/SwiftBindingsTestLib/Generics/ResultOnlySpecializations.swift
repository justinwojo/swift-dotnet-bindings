// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Specializations C# can only tell apart by their result
//
// `SheetColumnReader.read<T: SheetCellDecodable>(_ type: T.Type = T.self, at:) -> T` names its type
// parameter only in a defaulted metatype argument and in its result. The protocol has a static
// requirement, so C# can bind the method only as one closed member per conformer, and each of those
// leaves the defaulted metatype out: under the Swift name every one would be `Read(nint)`, which C#
// cannot overload on the result. Each member is named by its conformer instead, so a struct, a class
// and an enum with payloads each get their own. `SheetLevel` conforms as well but projects as a plain
// C# enum, which this lane cannot return, so it gets no member.

/// A value one sheet column decodes into. The static requirement makes it impossible for C# to
/// implement.
public protocol SheetCellDecodable {
    /// Decodes the value from a raw column.
    static func fromSheetCell(_ raw: String) throws -> Self
    /// What the decoded value holds, read back through the witness table.
    var sheetSummary: String { get }
}

/// A failed column decode.
public enum SheetDecodeError: Error {
    case columnOutOfRange
    case malformed
}

/// A struct conformer: a measurement in a real column.
public struct SheetMeasure: SheetCellDecodable {
    public var value: Double
    public init(value: Double) { self.value = value }
    public static func fromSheetCell(_ raw: String) throws -> SheetMeasure {
        guard let value = Double(raw) else { throw SheetDecodeError.malformed }
        return SheetMeasure(value: value)
    }
    public var sheetSummary: String { "measure \(value)" }
}

/// A class conformer: a tag in a text column.
public final class SheetTag: SheetCellDecodable {
    public let text: String
    public init(text: String) { self.text = text }
    public static func fromSheetCell(_ raw: String) throws -> SheetTag {
        guard !raw.isEmpty else { throw SheetDecodeError.malformed }
        return SheetTag(text: raw)
    }
    public var sheetSummary: String { "tag \(text)" }
}

/// An enum conformer with payloads: a count, or a reading that was not taken.
public enum SheetReading: SheetCellDecodable {
    case count(Int)
    case notTaken(reason: String)
    public static func fromSheetCell(_ raw: String) throws -> SheetReading {
        if let count = Int(raw) { return .count(count) }
        return .notTaken(reason: raw)
    }
    public var sheetSummary: String {
        switch self {
        case .count(let count): return "count \(count)"
        case .notTaken(let reason): return "not taken: \(reason)"
        }
    }
    /// The count, or -1 for a reading that was not taken.
    public var countOrMinusOne: Int {
        if case .count(let count) = self { return count }
        return -1
    }
}

/// A conformer the lane cannot return (a plain C# enum), so `read` has no member for it. Its witness
/// does not throw, which a throwing requirement allows.
public enum SheetLevel: Int, SheetCellDecodable {
    case low = 0
    case high = 1
    public static func fromSheetCell(_ raw: String) -> SheetLevel {
        Int(raw).flatMap(SheetLevel.init(rawValue:)) ?? .low
    }
    public var sheetSummary: String { self == .high ? "level high" : "level low" }
}

/// A fixed sheet row: "2.5", "urgent", "7", "skipped", "1".
public final class SheetColumnReader {
    private let columns = ["2.5", "urgent", "7", "skipped", "1"]

    public init() {}

    /// Decodes the column at `index` as `T`.
    public func read<T: SheetCellDecodable>(_ type: T.Type = T.self, at index: Int) throws -> T {
        guard columns.indices.contains(index) else { throw SheetDecodeError.columnOutOfRange }
        return try T.fromSheetCell(columns[index])
    }

    /// The summary of the column at `index` decoded as a level, which C# reaches through this
    /// non-generic member rather than a specialization.
    public func levelSummary(at index: Int) throws -> String {
        try read(SheetLevel.self, at: index).sheetSummary
    }
}
