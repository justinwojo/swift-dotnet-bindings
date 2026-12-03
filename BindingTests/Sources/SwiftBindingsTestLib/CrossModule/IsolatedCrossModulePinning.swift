// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation
import SwiftBindingsTestLibDependency

// MARK: - Isolated extension members on a type of another module
//
// Each synchronous member below is isolated to the global actor, so its binding awaits it. From that
// async body Swift prefers an `async` declaration that accepts the call: here one this extension
// declares beside it (`pinLocal`), and ones the dependency declares on the type itself (`pinBump`,
// `pinPing`). The synchronous members return `value + 1` (or 1), the async ones `value + extra`
// (or `extra`), with `extra` defaulting to 100, so the result says which body ran.

extension DependencyPinTarget {
    @BindingsTestGlobalActor public func pinLocal(_ value: Int32) -> Int32 {
        value + 1
    }

    public func pinLocal(_ value: Int32, extra: Int32 = 100) async -> Int32 {
        value + extra
    }

    /// Its async sibling is the dependency's `pinBump(_:extra:)`.
    @BindingsTestGlobalActor public func pinBump(_ value: Int32) -> Int32 {
        value + 1
    }

    /// Its async sibling is the dependency's `pinPing(extra:)`, and a call with no arguments has no
    /// full name to pin it by, so it is withheld.
    @BindingsTestGlobalActor public func pinPing() -> Int32 {
        1
    }
}
