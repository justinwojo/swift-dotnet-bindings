// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - A rethrows protocol requirement

/// The value a writer hands its closure.
public final class JournalBook {
    public var entries: [String] = []
    public init() {}
}

/// A class-bound protocol with a `rethrows` requirement. The generated conformance stub must be
/// `rethrows` too: a `throws` witness does not satisfy a `rethrows` requirement, and the conformance
/// (with every member taking the protocol) was withdrawn.
public protocol JournalWriter: AnyObject {
    var name: String { get }
    func write<T>(_ updates: (JournalBook) throws -> T) rethrows -> T
}

public final class MemoryJournalWriter: JournalWriter {
    public let name: String
    private let book = JournalBook()

    public init(name: String) { self.name = name }

    public func write<T>(_ updates: (JournalBook) throws -> T) rethrows -> T {
        try updates(book)
    }
}

/// Reads the writer's name through the protocol.
public func journalWriterName(_ writer: any JournalWriter) -> String { writer.name }
