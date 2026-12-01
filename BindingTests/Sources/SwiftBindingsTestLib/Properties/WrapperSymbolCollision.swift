// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// Three properties whose accessor wrappers were named by joining the type path and the property
// name with underscores: `WrapperSymbolOuter.Inner.label`, `WrapperSymbolOuter_Inner.label` and
// `WrapperSymbolOuter.Inner_label` all spelled one wrapper symbol. The first emitted won, and the
// other two properties silently called its getter. All three have the same type, so the
// colliding calls agree on arity and register widths and nothing at the call boundary notices:
// only the returned value shows the wrong property ran.

public struct WrapperSymbolOuter {
    public var marker: Int64

    public init() { marker = 1 }

    /// Collides with `Inner.label` and `WrapperSymbolOuter_Inner.label` under the old naming.
    public var Inner_label: String { "outer.Inner_label:\(marker)" }

    public struct Inner {
        public var marker: Int64

        public init() { marker = 2 }

        public var label: String { "outer.inner.label:\(marker)" }

        /// Same shape with an Int64 result.
        public var code: Int64 { 200 + marker }
    }

    /// Collides with `Inner.code` and `WrapperSymbolOuter_Inner.code` under the old naming.
    public var Inner_code: Int64 { 100 + marker }
}

public struct WrapperSymbolOuter_Inner {
    public var marker: Int64

    public init() { marker = 3 }

    public var label: String { "outer_inner.label:\(marker)" }

    public var code: Int64 { 300 + marker }
}
