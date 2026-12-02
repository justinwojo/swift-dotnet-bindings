// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// The Objective-C-rooted twin of `WritebackResultBox`: a generic class that inherits from
// `NSObject` and whose initializers take the class's own parameter `inout`. The new instance is
// the initializer's result, handed over at +1 before the C# side writes the argument back, and it
// holds a `TrackedRef` so an instance a throwing write-back orphaned shows as a leak.

public final class WritebackObjCBox<Value>: NSObject {
    public let ref: TrackedRef

    /// Leaves the argument as it was.
    public init(_ value: inout Value, tag: Int32) {
        ref = TrackedRef(tag: tag)
        super.init()
    }

    /// Replaces the argument with `replacement`, so the caller can observe Swift's write.
    public init(_ value: inout Value, replacingWith replacement: Value, tag: Int32) {
        value = replacement
        ref = TrackedRef(tag: tag)
        super.init()
    }
}

/// The throwing twin, for the exit where Swift threw and the write-back after it throws too: Swift's
/// error (holding a `TrackedRef`) must still be raised and released. A negative tag makes Swift throw.
public final class WritebackThrowingObjCBox<Value>: NSObject {
    public let ref: TrackedRef

    public init(_ value: inout Value, tag: Int32) throws {
        if tag < 0 { throw WritebackThrowingError.refused(TrackedRef(tag: tag)) }
        ref = TrackedRef(tag: tag)
        super.init()
    }
}
