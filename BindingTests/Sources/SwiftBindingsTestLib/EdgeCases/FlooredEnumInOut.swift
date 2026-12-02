// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// An `inout` enum argument crosses into Swift exactly as a by-value one does, so a case floored
// above the running OS must be refused before the call in both. The `@objc` enum is stored as its
// raw value, so nothing on the Swift side refuses an unknown one; the binding has to.

/// An `@objc` enum with a case floored above every OS the tests run on.
@objc public enum FlooredObjCLevel: Int {
    case low = 0
    case mid = 1

    @available(iOS 99.0, macOS 99.0, tvOS 99.0, macCatalyst 99.0, *)
    case future = 2
}

/// A by-value argument: the raw value Swift received.
public func flooredObjCLevelRawValue(_ level: FlooredObjCLevel) -> Int {
    level.rawValue
}

/// An `inout` argument: the raw value Swift received, after which Swift writes `.mid` back.
public func flooredObjCLevelInOutRawValue(_ level: inout FlooredObjCLevel) -> Int {
    let received = level.rawValue
    level = .mid
    return received
}

/// An `inout` Swift raw-value enum: the raw value Swift received, after which Swift writes
/// `.standard` back.
public func flooredCaseModeInOutRawValue(_ mode: inout FlooredCaseMode) -> Int32 {
    let received = mode.rawValue
    mode = .standard
    return received
}
