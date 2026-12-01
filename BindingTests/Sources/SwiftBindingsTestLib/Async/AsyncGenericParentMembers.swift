// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Async members of a generic class
//
// A generic class whose async methods and async property return its own type parameter,
// an Optional of it, a concrete value, or throw. Each is awaited from C# on two
// instantiations (a value type and a reference type) to prove the completion reaches the
// right instantiation's result marshalling.

public enum AsyncGenericSourceError: Error {
    case requested
    case unavailable
}

/// A response envelope generic over the source's value, as an async property's type.
public struct AsyncGenericSourceResponse<Value> {
    public let value: Value
    public let attempt: Int32

    public init(value: Value, attempt: Int32) {
        self.value = value
        self.attempt = attempt
    }
}

/// A generic value source whose reads suspend.
public final class AsyncGenericSource<Value> {
    private let value: Value
    private var reads: Int32 = 0

    public init(_ value: Value) {
        self.value = value
    }

    /// The stored value, after a suspension point.
    public func load() async -> Value {
        await Task.yield()
        reads += 1
        return value
    }

    /// The stored value, or nil when `returnNil` is set.
    public func loadOptional(returnNil: Bool) async -> Value? {
        await Task.yield()
        reads += 1
        return returnNil ? nil : value
    }

    /// The stored value, or throws when `fail` is set.
    public func loadOrThrow(fail: Bool) async throws -> Value {
        await Task.yield()
        if fail { throw AsyncGenericSourceError.requested }
        reads += 1
        return value
    }

    /// How many reads have completed (a return that does not mention `Value`).
    public func readCount() async -> Int32 {
        await Task.yield()
        return reads
    }

    /// The stored value as an async property.
    public var current: Value {
        get async {
            await Task.yield()
            return value
        }
    }

    /// The stored value in a response envelope generic over `Value`, as an async property.
    public var response: AsyncGenericSourceResponse<Value> {
        get async {
            await Task.yield()
            reads += 1
            return AsyncGenericSourceResponse(value: value, attempt: reads)
        }
    }

    /// The stored value wrapped in a `Result`, as an async property.
    public var result: Result<Value, AsyncGenericSourceError> {
        get async {
            await Task.yield()
            return .success(value)
        }
    }
}

/// A source over a `Data` whose storage only the source holds: a result read out of the
/// completion slot must hold a reference of its own, or freeing the source frees what it views.
public func makeAsyncDataSource(byteCount: Int32) -> AsyncGenericSource<Data> {
    AsyncGenericSource(Data(repeating: 0xAB, count: Int(byteCount)))
}
