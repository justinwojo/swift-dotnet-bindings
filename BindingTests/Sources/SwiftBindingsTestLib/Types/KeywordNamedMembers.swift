// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// MARK: - Members whose C# name is not their Swift name
//
// The parser stores a method named with a C# keyword under an underscore (`lock` as `_lock`), and a
// Swift keyword needs backticks wherever generated Swift declares it, and after a dot when it is
// `init`. Generated Swift has to reach each member under its Swift spelling, escaped where Swift
// needs it; a wrapper that spells the C# name fails to compile and the member is withdrawn. Every
// member returns a value only it computes, so a call that reaches another member fails.

/// A generic class with stored properties named after Swift keywords, read and written through
/// dispatch protocols that redeclare each property.
public final class KeywordGenericSlot<T> {
    public var `default`: String
    public var `repeat`: String
    public var `init`: Int32
    public var item: T

    public init(item: T) {
        self.default = "d"
        self.repeat = "r"
        self.`init` = 3
        self.item = item
    }

    public func joined() -> String { "\(self.default)|\(self.repeat)|\(self.`init`)" }
}

/// A class with a property named `init`.
public final class KeywordInitHolder {
    public var `init`: Int32 = 5

    public init() {}

    public func total() -> Int32 { self.`init` + KeywordInitShared.`init` }
}

/// A class with a static property named `init`. (C# cannot give a static and an instance property
/// of one type the same name, so it has a type of its own.)
public final class KeywordInitShared {
    public static var `init`: Int32 = 6

    public init() {}
}

/// A struct with a property named `init`.
public struct KeywordInitValue {
    public var `init`: Int32 = 7

    public init() {}

    public func doubled() -> Int32 { self.`init` * 2 }
}

/// A simple enum with a case named `init`.
public enum KeywordInitCase {
    case `init`
    case other

    public var code: Int32 {
        switch self {
        case .`init`: return 11
        case .other: return 12
        }
    }
}

public func keywordInitCaseMake(_ first: Bool) -> KeywordInitCase { first ? .`init` : .other }

/// A payload enum with a case named `init`.
public enum KeywordInitChoice {
    case `init`(Int32)
    case other

    public var code: Int32 {
        switch self {
        case .`init`(let value): return value + 20
        case .other: return 30
        }
    }
}

/// The concrete type `KeywordShelf`'s keyword-named members are constrained to.
public final class KeywordShelfItem {
    public let value: Int32

    public init(value: Int32) { self.value = value }
}

/// A generic struct whose members on one closed specialization are named after keywords. The
/// specialization is a class: a primitive one (`T == Int32`) binds only static members, since its
/// closed C# type cannot carry an extension method.
public struct KeywordShelf<T> {
    public var item: T

    public init(item: T) { self.item = item }
}

extension KeywordShelf where T == KeywordShelfItem {
    /// A C#-keyword name: the item's value plus 1.
    public func lock() -> Int32 { item.value + 1 }

    /// A keyword of both languages: the item's value times 2.
    public func `default`() -> Int32 { item.value * 2 }

    /// A Swift keyword property: the item's value plus 100.
    public var `repeat`: Int32 { item.value + 100 }

    /// A property named `init`: the item's value plus 200.
    public var `init`: Int32 { item.value + 200 }
}

public func keywordShelfMake(_ value: Int32) -> KeywordShelf<KeywordShelfItem> {
    KeywordShelf(item: KeywordShelfItem(value: value))
}

/// Requirements named after keywords, each with an extension default.
public protocol KeywordLockable {
    func lock() -> Int32
    func `default`(for offset: Int32) -> Int32
}

extension KeywordLockable {
    public func lock() -> Int32 { 41 }
    public func `default`(for offset: Int32) -> Int32 { offset * 2 }

    /// An extension method named with a C# keyword that takes a closure, which binds through the
    /// closure bridge: 1 when the closure returns, 2 when it throws.
    public func checked(_ body: () throws -> Void) -> Int32 {
        do { try body(); return 1 } catch { return 2 }
    }

    /// An extension method named with a C# keyword that takes an `inout` value: adds 5 and returns it.
    public func fixed(_ value: inout Int32) -> Int32 {
        value += 5
        return value
    }
}

/// Takes every requirement from the extension.
public final class KeywordLockableDefaulted: KeywordLockable {
    public init() {}
}

/// Implements every requirement itself.
public final class KeywordLockableOwn: KeywordLockable {
    public init() {}
    public func lock() -> Int32 { 7 }
    public func `default`(for offset: Int32) -> Int32 { offset + 1000 }
}

/// Calls both requirements through the existential: `lock() * 10000 + default(for: 3)`.
public func keywordLockableRead(_ value: any KeywordLockable) -> Int32 {
    value.lock() * 10000 + value.default(for: 3)
}
