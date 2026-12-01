// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// A protocol-extension method that returns `Self`, reached through a non-frozen struct
// conformer. The binding surfaces it on the struct as an ordinary method returning the struct,
// so the managed side calls the wrapper the way it calls any method returning a non-frozen
// struct: it hands Swift a result buffer and expects it initialized. The wrapper has to agree
// on that shape — a result pointer first, then self, then the arguments — or the result buffer
// lands in self's slot and Swift copies uninitialized memory as the receiver.
//
// The conformer stores a String so a mis-read self is not a harmless bit pattern: copying it
// retains garbage. A class conformer of the same protocol keeps the reference-return arm
// covered beside it.

public protocol LoopClip {
    var clipName: String { get }
    var turns: Int64 { get }
    func renamed(_ name: String, turns: Int64) -> Self
}

extension LoopClip {
    /// Returns a copy repeated `count` times.
    public func repeated(count: Int32) -> Self {
        renamed("\(clipName)x\(count)", turns: turns * Int64(count))
    }

    /// Returns a copy that loops forever.
    public func repeatingForever() -> Self {
        renamed(clipName + "-forever", turns: -1)
    }

    /// Calls `cue` once and returns a copy marked as cued. A closure-bearing member reaches Swift
    /// through the closure bridge, which passes self first and reads a returned result.
    public func cued(_ cue: @escaping () -> Void) -> Self {
        cue()
        return renamed(clipName + "-cued", turns: turns + 1)
    }
}

/// A mutating member, on a refinement only the value conformers adopt.
public protocol MutableLoopClip: LoopClip {
    var isMutable: Bool { get }
}

extension MutableLoopClip {
    /// Renames the receiver in place and returns the renamed value.
    public mutating func bumped() -> Self {
        self = renamed(clipName + "+", turns: turns + 1)
        return self
    }
}

/// Non-frozen struct conformer with a reference-counted field.
public struct OrbitLoopClip: MutableLoopClip {
    public var clipName: String
    public var turns: Int64

    public init(clipName: String, turns: Int64) {
        self.clipName = clipName
        self.turns = turns
    }

    public var isMutable: Bool { true }

    public func renamed(_ name: String, turns: Int64) -> OrbitLoopClip {
        OrbitLoopClip(clipName: name, turns: turns)
    }
}

/// Class conformer of the same protocol: the reference-return arm.
public final class GroupLoopClip: LoopClip {
    public let clipName: String
    public let turns: Int64

    public init(clipName: String, turns: Int64) {
        self.clipName = clipName
        self.turns = turns
    }

    public func renamed(_ name: String, turns: Int64) -> Self {
        Self.make(name, turns)
    }

    private static func make<T: GroupLoopClip>(_ name: String, _ turns: Int64) -> T {
        GroupLoopClip(clipName: name, turns: turns) as! T
    }
}
