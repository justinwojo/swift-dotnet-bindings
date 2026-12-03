// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - An @objc enum value that names no case
//
// An `@objc` enum crosses as its raw value, which the wrapper turns back into the case with
// `init(rawValue:)`; a C# value naming no case (`default`, a cast) has no case to become, and Swift
// stops the process on it. Such a value is refused with an exception before it crosses.

@objc public enum ObjcSignalLevel: Int {
    case quiet = 1
    case loud = 5
}

public final class ObjcSignalMeter {
    public init() {}

    public func weight(_ level: ObjcSignalLevel) -> Int32 {
        level == .quiet ? 10 : 50
    }

    public static func describe(_ level: ObjcSignalLevel) -> Int32 {
        level == .quiet ? 11 : 55
    }
}

public func objcSignalWeight(_ level: ObjcSignalLevel) -> Int32 {
    level == .quiet ? 100 : 500
}

// MARK: - A callback returning an enum value to Swift
//
// Swift calls a C# delegate and rebuilds the enum from the value it returns. A value naming no case
// cannot become one, so the callback refuses it: the process ends with a message naming the type
// and the value (no error can reach a non-throwing Swift closure), and a throwing closure throws.

public enum CallbackPickedMode {
    case first
    case second
}

public func pickCallbackMode(_ pick: (Int32) -> CallbackPickedMode) -> Int32 {
    pick(1) == .first ? 1 : 2
}

public func pickCallbackModeThrowing(_ pick: (Int32) throws -> CallbackPickedMode) -> Int32 {
    do {
        return try pick(1) == .first ? 1 : 2
    } catch {
        return -1
    }
}

public func pickObjcSignalLevel(_ pick: (Int32) -> ObjcSignalLevel) -> Int32 {
    pick(1) == .quiet ? 1 : 5
}

public func pickObjcSignalLevelThrowing(_ pick: (Int32) throws -> ObjcSignalLevel) -> Int32 {
    do {
        return try pick(1) == .quiet ? 1 : 5
    } catch {
        return -1
    }
}

// MARK: - A settable property of an enum with cases
//
// The setter mutates `self`, which a C# enum receiver passed by value would lose.

public enum SettableDial: Int32 {
    case low = 1
    case mid = 2
    case high = 3

    public var step: Int32 {
        get { rawValue }
        set {
            switch newValue {
            case ..<2: self = .low
            case 2: self = .mid
            default: self = .high
            }
        }
    }
}
