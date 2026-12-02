// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation

// MARK: - Actor-isolated instance properties
//
// Reading an actor's isolated property from outside the actor needs `await`, exactly like calling
// one of its isolated methods: the read has to run on the actor's executor. The binding lifts the
// getter to an async method (as it does the actor's isolated methods) instead of reading the
// property through a synchronous entry point, which would race with the actor's own writes.
//
// `stepCount` is a stored `var` (settable only inside the actor, so the binding has no setter),
// `stepLabel` a computed property, and `limit` a stored `let`, which callers in another module
// still read with `await`. The nonisolated property stays a synchronous C# property.

public actor ActorStepper {
    public var stepCount: Int32 = 0
    public let limit: Int32

    public init(limit: Int32) {
        self.limit = limit
    }

    public var stepLabel: String {
        return "step \(stepCount) of \(limit)"
    }

    /// Bumps the stored count `times` times, yielding between each, so a concurrent reader of
    /// `stepCount` interleaves with the writes on the actor's executor.
    public func advance(_ times: Int32) async -> Int32 {
        for _ in 0..<times {
            stepCount += 1
            await Task.yield()
        }
        return stepCount
    }

    nonisolated public var kind: String {
        return "ActorStepper"
    }
}

public func makeActorStepper(limit: Int32) -> ActorStepper {
    return ActorStepper(limit: limit)
}
