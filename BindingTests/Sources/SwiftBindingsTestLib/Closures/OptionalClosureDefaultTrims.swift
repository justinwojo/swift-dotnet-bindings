// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Default-argument trims ahead of optional closures no bridge carries

/// A source the fetcher reads its path from.
public protocol FetchSource {
    func path() -> String
}

public struct FetchPath: FetchSource {
    public let value: String
    public init(value: String) { self.value = value }
    public func path() -> String { value }
}

public final class FetchTicket {
    public let summary: String
    init(summary: String) { self.summary = summary }
}

/// A method whose trailing defaults are optional closures no bridge carries (an `inout` request and
/// a tuple-returning destination). The full member cannot bind, so the shorter forms are recovered
/// by dropping trailing defaults; a form that keeps one of those closures must not be among them,
/// since its P/Invoke cannot carry the closure its public signature declares, and it failed the C#
/// compile and took the recovered forms down with it.
open class TicketFetcher {
    public typealias Modifier = (inout URLRequest) throws -> Void
    public typealias Destination = (URL, HTTPURLResponse) -> (destinationURL: URL, options: Int)

    public init() {}

    open func fetch(_ source: any FetchSource,
                    retries: Int = 0,
                    modifier: Modifier? = nil,
                    to destination: Destination? = nil) -> FetchTicket {
        FetchTicket(summary: "\(source.path())|\(retries)|\(modifier == nil)|\(destination == nil)")
    }
}
