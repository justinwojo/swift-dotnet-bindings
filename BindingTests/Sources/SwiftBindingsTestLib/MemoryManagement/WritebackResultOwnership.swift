// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// A member that takes a generic value `inout` writes it back into the C# argument after Swift
// returns, and a write-back can throw (the argument's managed carrier fails to build). By then
// Swift has already handed over the member's result at +1, unread. Each member below returns a
// value holding a `TrackedRef` beside an `inout` generic argument, so a leak probe can tell a
// result that was released on that throwing exit from one that was orphaned. The members never
// change the argument, so a carrier that can be written in but not read back reaches the
// write-back with a valid value.

/// Instance members on a generic type: the argument is the type's own parameter.
public struct WritebackResultProbe<Value> {
    public init() {}

    /// A non-frozen struct result, whose carrier adopts the result buffer once it reads it.
    public func makeTracked(_ value: inout Value, tag: Int32) -> TrackedRefStruct {
        TrackedRefStruct(value: tag)
    }

    /// A frozen struct result holding a reference, whose carrier copies out of the buffer.
    public func makeFrozenTracked(_ value: inout Value, tag: Int32) -> FrozenTrackedRefStruct {
        FrozenTrackedRefStruct(value: tag)
    }

    /// A class result, returned directly rather than through a result buffer.
    public func makeTrackedRef(_ value: inout Value, tag: Int32) -> TrackedRef {
        TrackedRef(tag: tag)
    }

    /// An Optional class result, returned directly as a retained pointer or null.
    public func makeOptionalTrackedRef(_ value: inout Value, tag: Int32) -> TrackedRef? {
        TrackedRef(tag: tag)
    }

    /// A String result, whose bytes the wrapper allocates for the managed side to copy and free.
    public func makeLabel(_ value: inout Value, tag: Int32) -> String {
        "label-\(tag)"
    }
}

/// A free function with its own generic parameter, which takes the direct Swift-convention import.
public func writebackMakeTracked<T>(_ value: inout T, tag: Int32) -> TrackedRefStruct {
    TrackedRefStruct(value: tag)
}

/// A generic class whose initializer takes the class's own parameter `inout`: the new instance is
/// the result, and it holds a `TrackedRef` so an orphaned instance shows.
public final class WritebackResultBox<Value> {
    public let ref: TrackedRef

    public init(_ value: inout Value, tag: Int32) {
        ref = TrackedRef(tag: tag)
    }

    /// A failable initializer: the result is the new instance or nil.
    public init?(_ value: inout Value, failableTag: Int32) {
        if failableTag < 0 { return nil }
        ref = TrackedRef(tag: failableTag)
    }
}
