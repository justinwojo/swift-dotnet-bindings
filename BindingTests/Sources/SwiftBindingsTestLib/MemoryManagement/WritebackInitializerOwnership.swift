// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// Throwing initializers that take a generic value `inout`, each called through its @_cdecl wrapper.
// The C# side writes the argument back after Swift returns and before it checks for Swift's error,
// and that write-back can throw. Swift may have built the instance (holding a `TrackedRef` a leak
// probe can see) or thrown an error (holding one too), with the result storage allocated ahead of
// the call; a throwing write-back must leave neither the instance nor the error orphaned, and
// destroy no storage Swift never wrote. A negative tag makes Swift throw.

public enum WritebackThrowingError: Error {
    case refused(TrackedRef)
}

/// A non-frozen generic struct: the binding holds it in a payload buffer allocated before the call.
public struct WritebackThrowingStructBox<Value> {
    public let ref: TrackedRef

    public init(_ value: inout Value, tag: Int32) throws {
        if tag < 0 { throw WritebackThrowingError.refused(TrackedRef(tag: tag)) }
        ref = TrackedRef(tag: tag)
    }
}

/// A frozen generic struct holding a reference.
@frozen
public struct WritebackThrowingFrozenBox<Value> {
    public let ref: TrackedRef

    public init(_ value: inout Value, tag: Int32) throws {
        if tag < 0 { throw WritebackThrowingError.refused(TrackedRef(tag: tag)) }
        ref = TrackedRef(tag: tag)
    }
}

/// A generic class: the new instance is returned as a retained pointer.
public final class WritebackThrowingClassBox<Value> {
    public let ref: TrackedRef

    public init(_ value: inout Value, tag: Int32) throws {
        if tag < 0 { throw WritebackThrowingError.refused(TrackedRef(tag: tag)) }
        ref = TrackedRef(tag: tag)
    }
}
