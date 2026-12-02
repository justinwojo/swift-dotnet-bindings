// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Throwing members of an enum that projects as a C# enum (payloadless cases, Int raw values), so
// its members bind through the enum's extensions class. Each member succeeds or throws on an input
// the caller picks, and the thrown error carries a payload, so the C# side can check both the
// success value and that the error arrives as the typed exception with its associated value.

/// The error every member below throws.
public enum SimpleEnumMemberError: Error {
    case unused
    case rejected(code: Int32)
}

/// A severity level, parsed from and rendered to text by throwing members.
public enum SimpleEnumThrowingLevel: Int {
    case low = 1
    case medium = 2
    case high = 3

    /// Parses a level name. Throws `rejected(code:)` with the text's length for an unknown name.
    public static func parse(_ text: String) throws -> SimpleEnumThrowingLevel {
        switch text {
        case "low": return .low
        case "medium": return .medium
        case "high": return .high
        default: throw SimpleEnumMemberError.rejected(code: Int32(text.count))
        }
    }

    /// The name of the level with `code` as its raw value. Throws `rejected(code:)` with the code
    /// for one that names no level.
    public static func name(forCode code: Int) throws -> String {
        guard let level = SimpleEnumThrowingLevel(rawValue: code) else {
            throw SimpleEnumMemberError.rejected(code: Int32(code))
        }
        return "\(level)"
    }

    /// Returns normally for a positive `code`; throws `rejected(code:)` otherwise.
    public static func validate(_ code: Int) throws {
        if code <= 0 { throw SimpleEnumMemberError.rejected(code: Int32(code)) }
    }

    /// The raw value times `scale`. Throws `rejected(code:)` with the scale for a negative one.
    public func weight(_ scale: Int) throws -> Int {
        if scale < 0 { throw SimpleEnumMemberError.rejected(code: Int32(scale)) }
        return rawValue * scale
    }

    /// The next level up. Throws `rejected(code: 99)` from the highest.
    public func next() throws -> SimpleEnumThrowingLevel {
        switch self {
        case .low: return .medium
        case .medium: return .high
        case .high: throw SimpleEnumMemberError.rejected(code: 99)
        }
    }

    /// The level's name after `prefix`. Throws `rejected(code: 0)` for an empty prefix.
    public func label(_ prefix: String) throws -> String {
        if prefix.isEmpty { throw SimpleEnumMemberError.rejected(code: 0) }
        return "\(prefix)\(self)"
    }

    /// The raw value, except that reading it on `high` throws `rejected(code: 3)`.
    public var checkedRank: Int {
        get throws {
            if self == .high { throw SimpleEnumMemberError.rejected(code: 3) }
            return rawValue
        }
    }

    /// The name, except that reading it on `low` throws `rejected(code: 1)`.
    public var checkedName: String {
        get throws {
            if self == .low { throw SimpleEnumMemberError.rejected(code: 1) }
            return "\(self)"
        }
    }

    /// The raw value plus `offset`, read through a throwing subscript. Throws `rejected(code:)`
    /// with the offset for a negative one.
    public subscript(offset: Int) -> Int {
        get throws {
            if offset < 0 { throw SimpleEnumMemberError.rejected(code: Int32(offset)) }
            return rawValue + offset
        }
    }

    /// The default level, or `rejected(code: 7)` while static reads are set to fail.
    public static var preferred: SimpleEnumThrowingLevel {
        get throws {
            if simpleEnumThrowingStaticReadsFail { throw SimpleEnumMemberError.rejected(code: 7) }
            return .medium
        }
    }

    /// A short description, or `rejected(code: 8)` while static reads are set to fail.
    public static var summary: String? {
        get throws {
            if simpleEnumThrowingStaticReadsFail { throw SimpleEnumMemberError.rejected(code: 8) }
            return "three levels"
        }
    }
}

nonisolated(unsafe) private var simpleEnumThrowingStaticReadsFail = false

/// Sets whether reading the throwing static properties of `SimpleEnumThrowingLevel` throws.
public func setSimpleEnumThrowingStaticReadsFail(_ fail: Bool) {
    simpleEnumThrowingStaticReadsFail = fail
}
