// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Async members a later module's isolated extension members sit beside
//
// The main test module extends `DependencyPinTarget` with synchronous members isolated to its global
// actor, which its binding awaits. From that async body Swift prefers an `async` declaration, so each
// async member here, which accepts the same call through its defaulted `extra`, would take the call:
// `value + extra` (`extra` defaults to 100) from these, `value + 1` from the extension's, so the
// result says which body ran.

public final class DependencyPinTarget {
    public init() {}

    public func pinBump(_ value: Int32, extra: Int32 = 100) async -> Int32 {
        value + extra
    }

    public func pinPing(extra: Int32 = 100) async -> Int32 {
        extra
    }
}
