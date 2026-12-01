// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// Fixture for the ExistentialBypassEmitter non-void return path. Each method has an
// omittable existential-in-bound-generic parameter (`[any Equatable] = []`) AND returns
// `any Describable`. Without the void-return gate lift, these skip entirely.

public class ExistentialReturnBypassHost {
    private let stored: SimpleItem

    public init(label: String) {
        self.stored = SimpleItem(id: "erb", label: label)
    }

    // Instance method on class returning `any Describable`, with an omittable existential
    // param (Array<any Equatable> has default []). Hits the class branch of the bypass.
    public func makeItem(_ filters: [any Equatable] = []) -> any Describable {
        _ = filters
        return stored
    }
}

public struct ExistentialReturnBypassStructHost {
    private let label: String
    private var handle: SimpleItem

    public init(label: String) {
        self.label = label
        self.handle = SimpleItem(id: "erb-s", label: label)
    }

    // Non-frozen struct method returning an existential. Drives the struct branch
    // (self passed via UnsafeMutableRawPointer → pointee).
    public func makeItem(_ filters: [any Equatable] = []) -> any Describable {
        _ = filters
        return handle
    }
}

// Fixture for a defaulted existential parameter on a method whose return the bypass does not
// write itself: a struct, a string, a class, a throwing call and a static one. The full member
// cannot cross (its `[any Equatable]` argument has no C# projection), so each binds as the call
// that leaves the defaulted argument to Swift and returns its value through ordinary marshalling.

public struct ExistentialReturnSummary {
    public var label: String
    public var count: Int

    public init(label: String, count: Int) {
        self.label = label
        self.count = count
    }
}

public final class ExistentialReturnTicket {
    public let code: Int
    public let owner: String

    public init(code: Int, owner: String) {
        self.code = code
        self.owner = owner
    }
}

public enum ExistentialReturnFailure: Error {
    case refused(Int)
}

public class ExistentialReturnRecoveryHost {
    private let name: String

    public init(name: String) {
        self.name = name
    }

    // Struct return, with a kept argument ahead of the defaulted existential.
    public func summarize(times: Int, filters: [any Equatable] = []) -> ExistentialReturnSummary {
        ExistentialReturnSummary(label: name, count: times + filters.count)
    }

    // String return.
    public func describe(prefix: String, filters: [any Equatable] = []) -> String {
        "\(prefix):\(name):\(filters.count)"
    }

    // Class return; the ticket is a fresh object each call.
    public func issueTicket(code: Int, filters: [any Equatable] = []) -> ExistentialReturnTicket {
        ExistentialReturnTicket(code: code + filters.count, owner: name)
    }

    // Throwing call with a value return.
    public func checkedCount(limit: Int, filters: [any Equatable] = []) throws -> Int {
        if limit < 0 { throw ExistentialReturnFailure.refused(limit) }
        return limit + filters.count
    }

    // Static call with a value return.
    public static func defaultSummary(label: String, filters: [any Equatable] = []) -> ExistentialReturnSummary {
        ExistentialReturnSummary(label: label, count: filters.count)
    }

    // Two overloads with nothing to leave to Swift: neither binds, and each keeps its own report row.
    public func reject(_ filters: [any Equatable]) -> Int { filters.count }
    public func reject(_ filters: [any Equatable], tag: String) -> Int { filters.count + tag.count }
}

public struct ExistentialReturnRecoveryStructHost {
    private let name: String

    public init(name: String) {
        self.name = name
    }

    // String return on a non-frozen struct receiver.
    public func describe(prefix: String, filters: [any Equatable] = []) -> String {
        "\(prefix)/\(name)/\(filters.count)"
    }
}
