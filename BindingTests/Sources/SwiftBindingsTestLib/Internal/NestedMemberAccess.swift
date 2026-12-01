// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// Two nested types share the leaf name `SealedBox`, and one of them has a
// `@usableFromInline internal init(combined:)` beside its `@inlinable public
// init(combined:)`. The generator reads each member's access level from the
// module interface, which used to key members by the innermost type name: the
// internal initializer's key `SealedBox.init(combined:)` then withdrew the
// public initializer of BOTH boxes, so the binding had no way to rebuild
// either box from its combined form. Keyed by the full nesting path, and with
// `@usableFromInline` members left to the ABI's own access attribute, both
// public initializers bind and the internal one stays out.

public enum NestedAccessSealA {
    @frozen public struct SealedBox {
        public let tag: Int

        @inlinable public init(combined: Int) {
            self.tag = combined &* 2
        }
    }
}

public enum NestedAccessSealB {
    public enum Mode {}
}

extension NestedAccessSealB.Mode {
    public struct SealedBox {
        @usableFromInline internal var storage: String

        public var tag: Int { Int(storage) ?? -1 }

        @usableFromInline internal init(combined: String) {
            storage = combined
        }

        @inlinable public init(combined: Int) {
            self.init(combined: String(combined &+ 1))
        }
    }
}
