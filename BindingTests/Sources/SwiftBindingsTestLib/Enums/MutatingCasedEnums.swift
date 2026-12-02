// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - A mutating member of an enum with cases
//
// The binding takes the receiver by reference and leaves in it the case the member left, as Swift does
// to a variable; a throwing member keeps a mutation it made before it threw, as Swift does.

public enum MutatingCasedSwitch: Int32 {
    case off = 0
    case on = 1

    public mutating func toggle() {
        self = self == .off ? .on : .off
    }

    public mutating func toggleReturningPrevious() -> Bool {
        let wasOn = self == .on
        self = wasOn ? .off : .on
        return wasOn
    }

    public mutating func set(_ on: Bool) {
        self = on ? .on : .off
    }

    public mutating func switchOnThenFail() throws {
        self = .on
        throw MutatingCasedSwitchError.refused
    }
}

public enum MutatingCasedSwitchError: Error {
    case refused
}

/// A resilient enum without raw values, whose C# constants are keyed by case name.
public enum MutatingCasedPhase {
    case early
    case middle
    case late

    public mutating func advance() {
        switch self {
        case .early: self = .middle
        case .middle: self = .late
        case .late: self = .early
        }
    }
}
