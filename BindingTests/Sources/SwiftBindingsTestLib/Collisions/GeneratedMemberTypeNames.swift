// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Nested types named like a member the binding generates
// Pattern: the C# projection of a Swift type carries members of its own (`Payload`, `Dispose`, a
// payload enum's `Tag` and `CaseTag`, a managed struct's `Buffer` and `PayloadBuffer`). A nested Swift
// type of the same name made the generated type declare two members of one name, which cost the whole
// module. The nested type now takes a kind suffix (`PayloadInfo`, `TagKind`) and the generated member
// keeps its name.

/// A payload enum nesting a type under every name its projection uses.
public enum GeneratedNameMessage {
    case text(String)
    case count(Int)

    public struct Payload {
        public var size: Int
        public init(size: Int) { self.size = size }
    }

    public enum Tag {
        case alpha
        case beta
    }

    public struct CaseTag {
        public var raw: Int
        public init(raw: Int) { self.raw = raw }
    }

    public struct Dispose {
        public var count: Int
        public init(count: Int) { self.count = count }
    }

    public func payloadSize() -> Payload { Payload(size: 3) }
    public static func tag(isAlpha: Bool) -> Tag { isAlpha ? .alpha : .beta }
    public static func describeTag(_ tag: Tag) -> String { tag == .alpha ? "alpha" : "beta" }
}

/// A class nesting types named like its handle and its Dispose method.
public final class GeneratedNameHolder {
    public init() {}

    public struct Payload {
        public var value: Int
        public init(value: Int) { self.value = value }
    }

    public struct Dispose {
        public var value: Int
        public init(value: Int) { self.value = value }
    }

    public func doubled(_ payload: Payload) -> Int { payload.value * 2 }
}

/// A non-frozen struct, projected as a class, nesting a type named like its payload handle. It has no
/// buffer member, so its nested `Buffer` keeps its name.
public struct GeneratedNameEnvelope {
    public var name: String
    public init(name: String) { self.name = name }

    public struct Payload {
        public var count: Int
        public init(count: Int) { self.count = count }
    }

    public struct Buffer {
        public var bytes: Int
        public init(bytes: Int) { self.bytes = bytes }
    }

    public func buffer() -> Buffer { Buffer(bytes: name.count) }
}

/// A frozen struct C# keeps in a managed buffer, nesting types named like its buffer members.
@frozen
public struct GeneratedNameRecord {
    public var name: String
    public var count: Int
    public init(name: String, count: Int) { self.name = name; self.count = count }

    public struct Buffer {
        public var bytes: Int
        public init(bytes: Int) { self.bytes = bytes }
    }

    public struct PayloadBuffer {
        public var items: Int
        public init(items: Int) { self.items = items }
    }

    public func makeBuffer() -> Buffer { Buffer(bytes: count) }
}
