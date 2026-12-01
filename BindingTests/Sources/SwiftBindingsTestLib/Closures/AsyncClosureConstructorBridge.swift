// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// Async closures carried by an initializer, and the argument kinds the async
// closure bridge carries besides primitives, strings and Swift classes.
//
// An initializer reaches Swift through its @_cdecl constructor wrapper. For an
// async closure parameter that wrapper declares the (context, startFunc) pair
// the C# P/Invoke passes and hands the initializer an adapter that calls back
// into C#. The hosts below store the closure and run it later, from an async
// method, after the wrapper has returned — so the adapter has to keep the C#
// context alive for as long as the stored closure is.

import Foundation

/// Stores an async closure that takes a Bool, received next to an array: the
/// array alone makes the initializer need its wrapper, and before the wrapper
/// carried async closures this initializer was skipped as if the array were the
/// reason.
public final class AsyncClosureConstructorHost {
    private let weights: [Int32]
    private let transform: (Int32, Bool) async throws -> Int32

    public init(weights: [Int32], transform: @escaping (Int32, Bool) async throws -> Int32) {
        self.weights = weights
        self.transform = transform
    }

    /// Runs the stored closure once per weight and sums the results.
    public func run(negate: Bool) async throws -> Int32 {
        var total: Int32 = 0
        for weight in weights {
            total += try await transform(weight, negate)
        }
        return total
    }
}

/// A struct initializer taking a non-throwing async closure.
public struct AsyncClosureConstructorValue {
    public let seed: Int32
    private let next: (Int32) async -> Int32

    public init(seed: Int32, next: @escaping (Int32) async -> Int32) {
        self.seed = seed
        self.next = next
    }

    public func runNext() async -> Int32 {
        return await next(seed)
    }
}

/// A Swift class rooted in NSObject, handed to an async closure as an
/// Objective-C class argument.
public final class AsyncClosureObjCProbe: NSObject {
    public let label: String

    public init(label: String) {
        self.label = label
        super.init()
    }
}

public final class AsyncClosureObjCArgumentHost {
    public init() {}

    /// Makes a probe and hands it to `render`.
    public func render(label: String, render: @escaping (AsyncClosureObjCProbe) async throws -> Int32) async throws -> Int32 {
        return try await render(AsyncClosureObjCProbe(label: label))
    }
}

/// An async initializer awaiting its async closure. It is not a constructor-wrapper member: the
/// async method wrapper carries it, and builds the closure's adapter inside its task.
public final class AsyncClosureAsyncInitHost {
    public let value: Int32

    public init(_ provider: @escaping () async -> Int32) async {
        value = await provider()
    }
}
