// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// An enum with payload cases that also declares its own initializers. Its C# projection is a
// class, and each initializer must reach C# as something a consumer can call, or be reported as
// skipped; it must never be counted as bound while nothing is emitted for it.

public enum PayloadInitEvent {
    case tagged(String)
    case count(Int)
    case empty

    /// A labelled initializer shaped like `init(rawValue:)` on an enum that is not RawRepresentable.
    public init(rawValue: String) {
        self = rawValue.isEmpty ? .empty : .tagged(rawValue)
    }

    /// An unlabelled initializer.
    public init(_ count: Int) {
        self = .count(count)
    }

    /// A failable initializer.
    public init?(code: Int) {
        guard code >= 0 else { return nil }
        self = .count(code)
    }

    /// A throwing initializer.
    public init(parsing text: String) throws {
        guard let n = Int(text) else { throw PayloadInitEventError.notANumber(text) }
        self = .count(n)
    }

    /// An initializer shaped like `Decodable.init(from:)`.
    public init(from decoder: any Decoder) throws {
        let container = try decoder.singleValueContainer()
        self = .tagged(try container.decode(String.self))
    }

    public var summary: String {
        switch self {
        case .tagged(let s): return "tagged:\(s)"
        case .count(let n): return "count:\(n)"
        case .empty: return "empty"
        }
    }
}

public enum PayloadInitEventError: Error {
    case notANumber(String)
}

public func payloadInitEventSummary(_ event: PayloadInitEvent) -> String { event.summary }
