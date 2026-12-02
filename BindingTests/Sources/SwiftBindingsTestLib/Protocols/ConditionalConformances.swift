// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Conformances of generic types, with and without a where-clause
//
// The ABI descriptor lists a generic type's conformances without their where-clauses, so a
// conformance declared `where T: Equatable` and one declared with no condition look alike there.
// The interface spells the difference. A conformance that holds for every `T` is declared on the
// open C# generic type; one that holds only for some `T` is not, because an instantiation whose
// argument does not conform has no witness table for Swift to use.

/// Equatable and Codable for every `T`: no stored `T`, so both are synthesized unconditionally.
public struct UnconditionalBox<T> {
    public var count: Int32
    public init(count: Int32) { self.count = count }
}

extension UnconditionalBox: Equatable {}
extension UnconditionalBox: Codable {}

/// The same conformances, declared in the type's own inheritance clause.
public struct UnconditionalTally<T>: Equatable, Codable {
    public var count: Int32
    public init(count: Int32) { self.count = count }
}

/// Equatable and Codable only when `T` is: the where-clause is the condition.
public struct ConditionalBox<T> {
    public var item: T
    public init(item: T) { self.item = item }
}

extension ConditionalBox: Equatable where T: Equatable {}
extension ConditionalBox: Encodable where T: Encodable {}
extension ConditionalBox: Decodable where T: Decodable {}

/// JSON of an Encodable existential, for the unconditional box read back through Swift.
public func conditionalConformanceJSON(_ value: any Encodable) -> String {
    let encoder = JSONEncoder()
    encoder.outputFormatting = [.sortedKeys]
    guard let data = try? encoder.encode(value) else { return "<encode failed>" }
    return String(decoding: data, as: UTF8.self)
}

// MARK: - Conformances spelled through a type alias
//
// The interface prints a conformance through an alias as the alias's name
// (`struct AliasedCodableBox<T> : SwiftBindingsTestLib.ConditionalConformancePersistable`), so the
// where-clause reader has to resolve the alias to learn it is `Codable`. Without that, a generic type
// whose conformance the ABI descriptor lists could not be proven unconditional and lost it.

public typealias ConditionalConformancePersistable = Codable
public typealias ConditionalConformanceStored = ConditionalConformancePersistable
public typealias ConditionalConformanceWritable = Encodable

/// Codable for every `T`, through an alias in the type's own inheritance clause.
public struct AliasedCodableBox<T>: ConditionalConformancePersistable {
    public var count: Int32
    public init(count: Int32) { self.count = count }
}

/// Codable for every `T`, through an alias of an alias in an extension.
public struct AliasedStoredBox<T> {
    public var count: Int32
    public init(count: Int32) { self.count = count }
}

extension AliasedStoredBox: ConditionalConformanceStored {}

/// Encodable only when `T` is, through an alias: still conditional.
public struct AliasedConditionalBox<T> {
    public var item: T
    public init(item: T) { self.item = item }
}

extension AliasedConditionalBox: ConditionalConformanceWritable where T: Encodable {}
