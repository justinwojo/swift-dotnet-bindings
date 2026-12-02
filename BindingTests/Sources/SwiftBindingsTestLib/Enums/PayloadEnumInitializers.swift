// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// Enums that declare their own initializers. Each initializer must reach C# as something a
// consumer can call, built the way a struct's initializer is (a constructor, or a TryCreate factory
// for a failable one), or be reported as skipped; it must never be counted as bound while nothing
// is emitted for it. Three projections are covered: a resilient payload enum and a frozen payload
// enum (both bound as classes) and a raw-value enum (bound as a C# enum, whose initializers become
// static factories on its extension class; a throwing one has no error route there and stays skipped).

/// A resilient payload enum.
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

    /// A labelled initializer whose label differs from the case's.
    public init(repeating text: String, times: Int) {
        self = .tagged(String(repeating: text, count: times))
    }

    /// A zero-argument initializer.
    public init() {
        self = .empty
    }

    /// A failable initializer.
    public init?(code: Int) {
        guard code >= 0 else { return nil }
        self = .count(code)
    }

    /// A throwing initializer. (Its C# parameter list differs from `init(rawValue:)`'s: two
    /// initializers of a payload type that project to the same constructor keep the first.)
    public init(parsing text: String, strict: Bool) throws {
        guard let n = Int(text), !strict || n >= 0 else { throw PayloadInitEventError.notANumber(text) }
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

/// A frozen payload enum with the same initializer shapes.
@frozen
public enum FrozenInitShape {
    case point
    case circle(radius: Double)
    case label(String)

    public init() {
        self = .point
    }

    public init(_ radius: Double) {
        self = .circle(radius: radius)
    }

    public init(text: String) {
        self = .label(text)
    }

    public init?(sides: Int) {
        guard sides == 0 else { return nil }
        self = .point
    }

    public init(parsing text: String, strict: Bool) throws {
        guard let radius = Double(text), !strict || radius >= 0 else { throw PayloadInitEventError.notANumber(text) }
        self = .circle(radius: radius)
    }

    public init(from decoder: any Decoder) throws {
        let container = try decoder.singleValueContainer()
        self = .label(try container.decode(String.self))
    }

    public var summary: String {
        switch self {
        case .point: return "point"
        case .circle(let radius): return "circle:\(radius)"
        case .label(let text): return "label:\(text)"
        }
    }
}

public func frozenInitShapeSummary(_ shape: FrozenInitShape) -> String { shape.summary }

/// A raw-value enum with initializers of its own beside `init?(rawValue:)`.
public enum RawInitPermission: String {
    case email
    case profile = "public_profile"
    case friends = "user_friends"

    /// The case whose raw value is `name`, or `.email` when no case has it.
    public init(_ name: String) {
        self = RawInitPermission(rawValue: name) ?? .email
    }

    public init(index: Int) {
        switch index {
        case 1: self = .profile
        case 2: self = .friends
        default: self = .email
        }
    }

    public init() {
        self = .profile
    }

    public init?(code: Int) {
        guard (0...2).contains(code) else { return nil }
        self.init(index: code)
    }

    public init(parsing text: String) throws {
        guard let value = RawInitPermission(rawValue: text) else { throw PayloadInitEventError.notANumber(text) }
        self = value
    }

    public init(from decoder: any Decoder) throws {
        let container = try decoder.singleValueContainer()
        self.init(try container.decode(String.self))
    }
}

public func rawInitPermissionName(_ permission: RawInitPermission) -> String { permission.rawValue }

/// An integral raw-value enum, bound as a C# enum: its initializers become static factories on
/// the extension class.
public enum RawInitLevel: Int {
    case low = 10
    case medium = 20
    case high = 30

    public init() {
        self = .medium
    }

    /// The level named `name`, or `.low` for any other name.
    public init(_ name: String) {
        switch name {
        case "medium": self = .medium
        case "high": self = .high
        default: self = .low
        }
    }

    /// Two initializers whose C# parameter lists coincide, told apart by their labels.
    public init(index: Int) {
        self = index >= 2 ? .high : index == 1 ? .medium : .low
    }

    public init(score: Int) {
        self = score >= 75 ? .high : score >= 40 ? .medium : .low
    }

    /// An initializer taking the enum itself and a flag.
    public init(raising level: RawInitLevel, enabled: Bool) {
        guard enabled else { self = level; return }
        switch level {
        case .low: self = .medium
        case .medium, .high: self = .high
        }
    }

    public init?(code: Int) {
        guard (0...2).contains(code) else { return nil }
        self.init(index: code)
    }

    /// A throwing initializer, which has no error route on the extension class.
    public init(parsing text: String) throws {
        guard let value = Int(text).flatMap(RawInitLevel.init(rawValue:)) else {
            throw PayloadInitEventError.notANumber(text)
        }
        self = value
    }
}

// Case associated values with defaults. A C# case factory takes the defaulted values as optional
// parameters where C# can spell the default, and otherwise gets a shorter overload that leaves
// them to Swift.

public enum DefaultedPayloadEvent {
    /// Literal defaults.
    case setup(currency: String = "usd", amount: Int = 100)
    /// A default C# cannot spell: a member of the payload's type.
    case origin(at: Double = .zero)
    /// A default read from a static property.
    case stamped(label: String, stamp: Int = DefaultedPayloadEvent.defaultStamp)
    /// A default computed by a function call.
    case seeded(value: Int = defaultedPayloadSeed())
    /// A closure payload with a default.
    case callback(name: String, transform: (Int) -> Int = { $0 * 2 })

    public static let defaultStamp = 42

    public var summary: String {
        switch self {
        case .setup(let currency, let amount): return "setup:\(currency):\(amount)"
        case .origin(let at): return "origin:\(at)"
        case .stamped(let label, let stamp): return "stamped:\(label):\(stamp)"
        case .seeded(let value): return "seeded:\(value)"
        case .callback(let name, let transform): return "callback:\(name):\(transform(5))"
        }
    }
}

public func defaultedPayloadSeed() -> Int { 7 }

public func defaultedPayloadEventSummary(_ event: DefaultedPayloadEvent) -> String { event.summary }
